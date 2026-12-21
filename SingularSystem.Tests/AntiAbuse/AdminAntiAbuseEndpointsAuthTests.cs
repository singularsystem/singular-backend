using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Configuration;
using SingularSystem.Controllers;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Interfaces;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;
using SingularSystem.Services.Antifraud;
using SingularSystem.Services.TrialQuota;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class AdminAntiAbuseEndpointsAuthTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();

        public void Dispose() => _harness.Dispose();

        [Fact]
        public void CheckoutAuditController_requires_Admin_role_and_never_allows_anonymous_on_antiabuse_endpoints()
        {
            var controllerType = typeof(CheckoutAuditController);
            var classAuthorize = controllerType.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToList();
            Assert.Contains(classAuthorize, a => string.Equals(a.Roles, "Admin", StringComparison.Ordinal));
            Assert.Empty(controllerType.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));

            var actionNames = new[]
            {
                nameof(CheckoutAuditController.ListRefundAlerts),
                nameof(CheckoutAuditController.CreateBlockRelease),
                nameof(CheckoutAuditController.ListBlockReleases),
                nameof(CheckoutAuditController.ListBlockedPurchases),
                nameof(CheckoutAuditController.MarkBlockedPurchaseRefunded)
            };

            foreach (var name in actionNames)
            {
                var method = controllerType.GetMethod(name);
                Assert.NotNull(method);
                Assert.Empty(method!.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
            }
        }

        [Fact]
        public async Task Authorization_policy_denies_unauthenticated_401_and_non_admin_403_and_allows_admin()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthorization();
            using var provider = services.BuildServiceProvider();
            var authService = provider.GetRequiredService<IAuthorizationService>();

            var policy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .RequireRole("Admin")
                .Build();

            // 1. Não autenticado -> falha (pipeline ASP.NET devolve 401 Challenge)
            var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
            var anonRes = await authService.AuthorizeAsync(anonymous, null, policy);
            Assert.False(anonRes.Succeeded);

            // 2. Autenticado sem role Admin -> falha (pipeline ASP.NET devolve 403 Forbid)
            var teacher = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new Claim(ClaimTypes.Role, "Teacher")
            }, "Bearer"));
            var teacherRes = await authService.AuthorizeAsync(teacher, null, policy);
            Assert.False(teacherRes.Succeeded);

            // 3. Autenticado com role Admin -> autorizado
            var admin = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new Claim(ClaimTypes.Role, "Admin")
            }, "Bearer"));
            var adminRes = await authService.AuthorizeAsync(admin, null, policy);
            Assert.True(adminRes.Succeeded);
        }

        [Fact]
        public void Unsupported_verbs_return_405_MethodNotAllowed()
        {
            var controller = CreateAdminController();

            Assert.Equal(StatusCodes.Status405MethodNotAllowed, Assert.IsType<StatusCodeResult>(controller.RefundAlertsMethodNotAllowed()).StatusCode);
            Assert.Equal(StatusCodes.Status405MethodNotAllowed, Assert.IsType<StatusCodeResult>(controller.BlockReleasesMethodNotAllowed()).StatusCode);
            Assert.Equal(StatusCodes.Status405MethodNotAllowed, Assert.IsType<StatusCodeResult>(controller.BlockedPurchasesMethodNotAllowed()).StatusCode);
            Assert.Equal(StatusCodes.Status405MethodNotAllowed, Assert.IsType<StatusCodeResult>(controller.MarkBlockedPurchaseRefundedMethodNotAllowed()).StatusCode);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("    ")]
        public async Task CreateBlockRelease_returns_400_for_invalid_reason_without_accessing_data(string? invalidReason)
        {
            var controller = CreateAdminController();

            var res = await controller.CreateBlockRelease(new CreateBlockReleaseRequest("ord-any", invalidReason));
            Assert.IsType<BadRequestObjectResult>(res);
        }

        [Fact]
        public async Task CreateBlockRelease_returns_400_for_reason_over_500_chars_and_404_for_unknown_order()
        {
            var controller = CreateAdminController();

            var tooLong = await controller.CreateBlockRelease(new CreateBlockReleaseRequest("ord-any", new string('x', 501)));
            Assert.IsType<BadRequestObjectResult>(tooLong);

            var unknown = await controller.CreateBlockRelease(new CreateBlockReleaseRequest("ord-inexistente-404", "Motivo válido"));
            Assert.IsType<NotFoundObjectResult>(unknown);
        }

        [Fact]
        public async Task List_endpoints_return_400_for_invalid_query_parameters_and_mark_refunded_returns_404_for_unknown()
        {
            var controller = CreateAdminController();

            Assert.IsType<BadRequestObjectResult>(await controller.ListRefundAlerts(type: "invalido"));
            Assert.IsType<BadRequestObjectResult>(await controller.ListRefundAlerts(page: 0));
            Assert.IsType<BadRequestObjectResult>(await controller.ListRefundAlerts(pageSize: 51));
            Assert.IsType<BadRequestObjectResult>(await controller.ListBlockReleases(page: 0));
            Assert.IsType<BadRequestObjectResult>(await controller.ListBlockedPurchases(status: "desconhecido"));
            Assert.IsType<NotFoundObjectResult>(await controller.MarkBlockedPurchaseRefunded("ord-inexistente"));
        }

        [Fact]
        public void Di_extensions_register_and_resolve_all_antiabuse_services_controllers_and_jobs()
        {
            // Task 14.1: garante que todas as extensões de DI resolvem PDFController, ProcessCheckoutEventJob,
            // CheckoutAuditController, RetentionCleanupJob e serviços antiabuso sem dependências faltantes.
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Checkout:HashCpfSecret"] = "segredo-di-teste",
                    ["Checkout:Kiwify:WebhookToken"] = "token-di-teste",
                    ["Checkout:Greenn:WebhookToken"] = "token-greenn-di-teste"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDataProtection();
            services.AddDbContext<AppDbContext>(opt => opt.UseInMemoryDatabase($"di-antiabuse-{Guid.NewGuid()}"));
            services.AddIdentityCore<ApplicationUser>()
                .AddRoles<IdentityRole>()
                .AddEntityFrameworkStores<AppDbContext>()
                .AddDefaultTokenProviders();

            services.Configure<CheckoutOptions>(config.GetSection(CheckoutOptions.SectionName));
            services.AddSingleton<CheckoutPayloadProtector>();
            services.AddScoped<ICheckoutGatewayAdapter, KiwifyGatewayAdapter>();
            services.AddScoped<ICheckoutGatewayAdapter, GreennGatewayAdapter>();
            services.AddScoped<ICheckoutGatewayAdapterSelector, CheckoutGatewayAdapterSelector>();
            services.AddScoped<ICheckoutProductPlanResolver, CheckoutProductPlanResolver>();
            services.AddScoped<ICheckoutAuditTrailService, CheckoutAuditTrailService>();
            services.AddScoped<ICheckoutEmailService, CheckoutEmailService>();
            services.AddScoped<IProvisioningService, ProvisioningService>();
            services.AddScoped<ISubscriptionTransitionService, SubscriptionTransitionService>();
            services.AddSingleton<ICheckoutJobScheduler>(new RecordingCheckoutJobScheduler());
            services.AddScoped<IProcessCheckoutEventJob, ProcessCheckoutEventJob>();
            services.AddSingleton<IPDFService, MinimalPdfService>();
            services.AddScoped<NotificationService>(sp => new NotificationService(
                sp.GetRequiredService<AppDbContext>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<NotificationService>.Instance,
                null!,
                sp.GetRequiredService<UserManager<ApplicationUser>>()));

            // Todas as extensões da Task 14.1
            services.AddTrialWindowService();
            services.AddTrialQuotaService();
            services.AddHashCpfService();
            services.AddRefundRecordService();
            services.AddRefundSeriesAlertService();
            services.AddPurchaseBlockService();
            services.AddBlockedPurchaseReleaseHandler();
            services.AddBlockedPurchaseReprocessor();
            services.AddBlockReleaseService();
            services.AddRetentionCleanupJob();
            services.AddReprocessBlockedPurchaseJob();

            using var provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true
            });

            using var scope = provider.CreateScope();
            var sp = scope.ServiceProvider;

            Assert.NotNull(sp.GetRequiredService<ITrialWindowService>());
            Assert.NotNull(sp.GetRequiredService<ITrialQuotaService>());
            Assert.NotNull(sp.GetRequiredService<IHashCpfService>());
            Assert.NotNull(sp.GetRequiredService<IRefundRecordService>());
            Assert.NotNull(sp.GetRequiredService<IRefundSeriesAlertService>());
            Assert.NotNull(sp.GetRequiredService<IPurchaseBlockService>());
            Assert.NotNull(sp.GetRequiredService<IBlockedPurchaseReleaseHandler>());
            Assert.NotNull(sp.GetRequiredService<IBlockedPurchaseReprocessor>());
            Assert.NotNull(sp.GetRequiredService<IBlockReleaseService>());
            Assert.NotNull(sp.GetRequiredService<IRetentionCleanupJob>());
            Assert.NotNull(sp.GetRequiredService<IReprocessBlockedPurchaseJob>());
            Assert.NotNull(sp.GetRequiredService<IProcessCheckoutEventJob>());

            var pdfController = ActivatorUtilities.CreateInstance<PDFController>(sp);
            var auditController = ActivatorUtilities.CreateInstance<CheckoutAuditController>(sp);
            Assert.NotNull(pdfController);
            Assert.NotNull(auditController);
        }

        private CheckoutAuditController CreateAdminController()
        {
            var monitor = new MutableOptionsMonitor<CheckoutOptions>(_harness.Options);
            var reprocessor = new BlockedPurchaseReprocessor(_harness.Db, _harness.AuditTrail, _harness.AdapterSelector, _harness.ProvisioningService);
            var releaseService = new BlockReleaseService(_harness.Db, reprocessor, monitor, _harness.Scheduler, _harness.AuditTrail);

            var controller = new CheckoutAuditController(
                _harness.Db,
                _harness.AuditTrail,
                _harness.Scheduler,
                releaseService,
                monitor);

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                        new Claim(ClaimTypes.Role, "Admin")
                    }, "TestAuth"))
                }
            };
            return controller;
        }
    }
}
