using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Interfaces;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;

namespace SingularSystem.Tests.Checkout
{
    public sealed class FakeEmailService : IEmailService
    {
        public List<(string To, string Subject, string Body, bool IsHtml)> SentEmails { get; } = new();
        public int FailuresBeforeSuccess { get; set; }
        public bool AlwaysFail { get; set; }
        public int AttemptCount { get; private set; }
        public Func<int, Exception>? ExceptionFactory { get; set; }

        public Task SendEmailAsync(string to, string subject, string body, bool isHtml = true)
        {
            AttemptCount++;
            if (AlwaysFail || AttemptCount <= FailuresBeforeSuccess)
            {
                throw ExceptionFactory?.Invoke(AttemptCount)
                    ?? new TimeoutException($"Simulated SMTP/Resend transient failure on attempt {AttemptCount}");
            }

            SentEmails.Add((to, subject, body, isHtml));
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Harness relacional (SQLite em memória ou em arquivo temporário para concorrência/restart real)
    /// com ASP.NET Identity real, transações reais e constraints UNIQUE reais.
    /// </summary>
    public sealed class CheckoutTestHarness : IDisposable
    {
        public const string DefaultSecret = "kiwify-token-de-teste";
        public const string DefaultGreennSecret = "greenn-token-de-teste";

        private readonly SqliteConnection? _inMemoryConnection;
        private readonly string? _tempDbPath;
        private readonly bool _ownsTempDbFile;
        public ServiceProvider ServiceProvider { get; }
        public IServiceScope Scope { get; }

        public AppDbContext Db { get; }
        public UserManager<ApplicationUser> UserManager { get; }
        public RoleManager<IdentityRole> RoleManager { get; }
        public CheckoutOptions Options { get; }
        public KiwifyGatewayAdapter Adapter { get; }
        public GreennGatewayAdapter GreennAdapter { get; }
        public ICheckoutGatewayAdapterSelector AdapterSelector { get; }
        public CheckoutPayloadProtector Protector { get; }
        public CheckoutAuditTrailService AuditTrail { get; }
        public CheckoutProductPlanResolver PlanResolver { get; }
        public RecordingCheckoutJobScheduler Scheduler { get; }
        public FakeEmailService EmailService { get; }
        public CheckoutEmailService EmailTemplateService { get; }
        public ProvisioningService ProvisioningService { get; }
        public SubscriptionTransitionService TransitionService { get; }
        public ProcessCheckoutEventJob ProcessJob { get; }
        public SendTransactionalEmailJob EmailJob { get; }
        public CheckoutWebhookController WebhookController { get; }
        public CapturingLogger<ProcessCheckoutEventJob> ProcessJobLogger { get; }
        public CapturingLogger<SendTransactionalEmailJob> EmailJobLogger { get; }
        public CapturingLogger<ProvisioningService> ProvisioningLogger { get; }
        public CapturingLogger<CheckoutWebhookController> WebhookLogger { get; }

        public string ConnectionString { get; }

        public CheckoutTestHarness(
            bool useTempFileSqlite = false,
            CheckoutOptions? customOptions = null,
            string? existingTempDbPath = null)
        {
            Options = customOptions ?? new CheckoutOptions
            {
                Kiwify = new KiwifyCheckoutOptions
                {
                    Enabled = true,
                    WebhookToken = DefaultSecret,
                    SignatureParam = "signature",
                    HmacAlgorithm = "SHA1"
                },
                Greenn = new GreennCheckoutOptions
                {
                    Enabled = true,
                    WebhookToken = DefaultGreennSecret
                },
                Retry = new CheckoutRetryOptions { Attempts = 3, DelaySeconds = 60 },
                EmailRetry = new CheckoutEmailRetryOptions { MaxAttempts = 5, InitialDelaySeconds = 30, MaxDelaySeconds = 480 },
                Alert = new CheckoutAlertOptions { WindowSeconds = 60 },
                TokenLifetimeHours = 24,
                FrontendUrl = "https://app.singularsystem.com.br"
            };

            if (useTempFileSqlite || !string.IsNullOrWhiteSpace(existingTempDbPath))
            {
                _ownsTempDbFile = string.IsNullOrWhiteSpace(existingTempDbPath);
                _tempDbPath = existingTempDbPath ?? Path.Combine(Path.GetTempPath(), $"singular-checkout-{Guid.NewGuid():N}.db");
                ConnectionString = $"Data Source={_tempDbPath};Pooling=False";
            }
            else
            {
                _inMemoryConnection = new SqliteConnection("DataSource=:memory:");
                _inMemoryConnection.Open();
                ConnectionString = _inMemoryConnection.ConnectionString;
            }

            Scheduler = new RecordingCheckoutJobScheduler();
            EmailService = new FakeEmailService();
            ProcessJobLogger = new CapturingLogger<ProcessCheckoutEventJob>();
            EmailJobLogger = new CapturingLogger<SendTransactionalEmailJob>();
            ProvisioningLogger = new CapturingLogger<ProvisioningService>();
            WebhookLogger = new CapturingLogger<CheckoutWebhookController>();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDataProtection();

            if (_inMemoryConnection is not null)
            {
                services.AddDbContext<AppDbContext>(opt => opt.UseSqlite(_inMemoryConnection));
            }
            else
            {
                services.AddDbContext<AppDbContext>(opt => opt.UseSqlite(ConnectionString));
            }

            services.AddIdentityCore<ApplicationUser>(opt =>
            {
                opt.User.RequireUniqueEmail = true;
                opt.Password.RequireUppercase = false;
                opt.Password.RequireLowercase = true;
                opt.Password.RequireDigit = true;
                opt.Password.RequireNonAlphanumeric = true;
                opt.Password.RequiredLength = 6;
            })
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();

            services.Configure<DataProtectionTokenProviderOptions>(opt =>
            {
                opt.TokenLifespan = TimeSpan.FromHours(Math.Max(1, Options.TokenLifetimeHours));
            });

            ServiceProvider = services.BuildServiceProvider();
            Scope = ServiceProvider.CreateScope();

            Db = Scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Db.Database.EnsureCreated();

            UserManager = Scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            RoleManager = Scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

            var dpProvider = Scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
            Protector = new CheckoutPayloadProtector(dpProvider);
            Adapter = new KiwifyGatewayAdapter(Options.Kiwify);
            GreennAdapter = new GreennGatewayAdapter(Options.Greenn);
            AdapterSelector = new CheckoutGatewayAdapterSelector(new ICheckoutGatewayAdapter[] { Adapter, GreennAdapter });
            AuditTrail = new CheckoutAuditTrailService(Db, Protector, new CapturingLogger<CheckoutAuditTrailService>());
            PlanResolver = new CheckoutProductPlanResolver(Db, Microsoft.Extensions.Options.Options.Create(Options));
            EmailTemplateService = new CheckoutEmailService(Options);
            ProvisioningService = new ProvisioningService(Db, UserManager, RoleManager, PlanResolver, Scheduler, ProvisioningLogger, checkoutOptions: Microsoft.Extensions.Options.Options.Create(Options), payloadProtector: Protector);
            TransitionService = new SubscriptionTransitionService(Db, UserManager, PlanResolver, new CapturingLogger<SubscriptionTransitionService>());

            ProcessJob = new ProcessCheckoutEventJob(
                Db, AdapterSelector, AuditTrail, ProvisioningService, TransitionService, Scheduler,
                Microsoft.Extensions.Options.Options.Create(Options), ProcessJobLogger);

            EmailJob = new SendTransactionalEmailJob(
                EmailService, EmailTemplateService, AuditTrail, Db,
                Microsoft.Extensions.Options.Options.Create(Options), EmailJobLogger, payloadProtector: Protector)
            {
                SkipRealDelayForTesting = true
            };

            WebhookController = new CheckoutWebhookController(AdapterSelector, Db, AuditTrail, Scheduler, WebhookLogger);
        }

        public async Task<IActionResult> SendSignedWebhookAsync(object payloadObject, string? secretOverride = null)
        {
            var json = JsonSerializer.Serialize(payloadObject);
            var body = Encoding.UTF8.GetBytes(json);
            var sig = KiwifyGatewayAdapter.ComputeSignatureHex(body, secretOverride ?? Options.Kiwify.WebhookToken);

            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = HttpMethods.Post;
            httpContext.Request.ContentType = "application/json";
            httpContext.Request.Body = new MemoryStream(body);
            httpContext.Request.ContentLength = body.Length;
            httpContext.Request.QueryString = new QueryString($"?signature={sig}");

            WebhookController.ControllerContext = new ControllerContext { HttpContext = httpContext };
            return await WebhookController.Webhook(CancellationToken.None);
        }

        public async Task DrainEnqueuedJobsAsync(bool alsoDrainEmails = true)
        {
            var processedCount = 0;
            while (processedCount < Scheduler.EnqueuedEvents.Count)
            {
                var item = Scheduler.EnqueuedEvents[processedCount++];
                await ProcessJob.ExecuteAsync(item.AuditEventId, item.JobId, CancellationToken.None);
            }

            if (alsoDrainEmails)
            {
                var emailCount = 0;
                while (emailCount < Scheduler.EnqueuedEmails.Count)
                {
                    var req = Scheduler.EnqueuedEmails[emailCount++];
                    await EmailJob.ExecuteAsync(req, CancellationToken.None);
                }
            }
        }

        public string? TempDbPath => _tempDbPath;

        public void Dispose()
        {
            Scope.Dispose();
            ServiceProvider.Dispose();
            _inMemoryConnection?.Dispose();
            if (_ownsTempDbFile && _tempDbPath is not null && System.IO.File.Exists(_tempDbPath))
            {
                try { System.IO.File.Delete(_tempDbPath); } catch { }
            }
        }
    }
}
