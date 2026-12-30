using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Amazon;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Authorization;
using SingularSystem.Configuration;
using SingularSystem.Controllers;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Domain.NeckBook;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Domain.Tenancy;
using SingularSystem.DTOs;
using SingularSystem.DTOs.Term;
using SingularSystem.DTOs.Users;
using SingularSystem.Filters;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Interfaces;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Security;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.Security
{
    public sealed class Stage3CheckoutUploadsAndProxyTests
    {
        private sealed class FakeTenantContext : ITenantContext
        {
            public string? TenantId { get; init; }
            public bool IsPrivatePlan { get; init; }
            public PlanSubscription? Subscription { get; init; }
        }

        private sealed class FakePlanService : IPlanService
        {
            private readonly PlanSubscription? _sub;
            public FakePlanService(PlanSubscription? sub = null) => _sub = sub;
            public Task<PlanSubscription?> GetActiveSubscriptionAsync(string tenantId) => Task.FromResult(_sub);
            public Task<PlanSubscription?> GetCurrentSubscriptionAsync(string tenantId) => Task.FromResult(_sub);
            public Task<QuotaResult> CheckStudentQuotaAsync(string tenantId) => Task.FromResult(new QuotaResult(true, 0, 100));
            public Task<QuotaResult> CheckStudentQuotaAsync(string tenantId, int additional) => Task.FromResult(new QuotaResult(true, 0, 100));
        }

        private sealed class FakeIbgeService : IIBGEService
        {
            public Task<IEnumerable<City>> GetCitiesByState(string uf) =>
                Task.FromResult<IEnumerable<City>>(Array.Empty<City>());
        }

        private sealed class FakeKeyResolver : IMunicipalityNeckBookKeyResolver
        {
            public Task<string?> ResolveApiKeyAsync(string? state, string? city, CancellationToken ct = default) =>
                Task.FromResult<string?>("fake-neckbook-key");
        }

        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
            public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(_handler(request));
        }

        private sealed class StubHttpClientFactory : IHttpClientFactory
        {
            private readonly HttpClient _client;
            public StubHttpClientFactory(HttpClient client) => _client = client;
            public HttpClient CreateClient(string name) => _client;
        }

        private sealed class FakeUserSummaryFactory : IUserSummaryFactory
        {
            public Task<UserSummaryResponse?> CreateAsync(ApplicationUser? user) =>
                Task.FromResult<UserSummaryResponse?>(user == null ? null : new UserSummaryResponse { ID = user.Id, FullName = user.FullName });
            public Task<Dictionary<string, UserSummaryResponse>> CreateManyAsync(IEnumerable<ApplicationUser> users) =>
                Task.FromResult(users.ToDictionary(u => u.Id, u => new UserSummaryResponse { ID = u.Id, FullName = u.FullName }));
        }

        private sealed class RecordingIssuerLogoStore : IIssuerLogoStore
        {
            public List<string> DeletedKeys { get; } = new();
            public int SaveCount { get; private set; }
            public Task<string> SaveAsync(Guid issuerProfileId, ValidatedLogo logo, CancellationToken ct = default)
            {
                SaveCount++;
                return Task.FromResult($"logos/{issuerProfileId}/logo-{SaveCount}.png");
            }
            public Task<byte[]?> TryReadAsync(string objectKey, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
            public string GetPreviewUrl(string objectKey, TimeSpan ttl) => $"https://example.test/{objectKey}";
            public Task DeleteAsync(string objectKey, CancellationToken ct = default)
            {
                DeletedKeys.Add(objectKey);
                return Task.CompletedTask;
            }
        }

        private sealed class OrderRecordingSignatureService : ISignatureService
        {
            private readonly Action _onDelete;
            public bool WasCalled { get; private set; }
            public OrderRecordingSignatureService(Action onDelete) => _onDelete = onDelete;
            public Task<bool> CreateDoc(Guid idDoc, string type) => Task.FromResult(true);
            public Task<bool> DeleteDoc(Guid idDoc, string type)
            {
                WasCalled = true;
                _onDelete();
                return Task.FromResult(true);
            }
            public Task<SignatureDocumentDetails?> GetDocumentDetails(string documentToken, bool bypassCooldown = false) => Task.FromResult<SignatureDocumentDetails?>(null);
            public Task<bool> SyncDocument(string documentToken, bool bypassCooldown = false) => Task.FromResult(true);
            public Task SyncPendingDocuments() => Task.CompletedTask;
        }

        private static byte[] BuildMinimalValidPng(int width = 320, int height = 100)
        {
            // Signature + IHDR chunk (enough for MagicByteFileContentInspector & LogoValidator)
            var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            bytes.AddRange(new byte[] { 0x00, 0x00, 0x00, 0x0D }); // IHDR length = 13
            bytes.AddRange(Encoding.ASCII.GetBytes("IHDR"));
            bytes.Add((byte)((width >> 24) & 0xFF));
            bytes.Add((byte)((width >> 16) & 0xFF));
            bytes.Add((byte)((width >> 8) & 0xFF));
            bytes.Add((byte)(width & 0xFF));
            bytes.Add((byte)((height >> 24) & 0xFF));
            bytes.Add((byte)((height >> 16) & 0xFF));
            bytes.Add((byte)((height >> 8) & 0xFF));
            bytes.Add((byte)(height & 0xFF));
            bytes.AddRange(new byte[] { 8, 2, 0, 0, 0 }); // bit depth, color type, comp, filter, interlace
            bytes.AddRange(new byte[] { 0, 0, 0, 0 }); // CRC placeholder
            return bytes.ToArray();
        }

        private static byte[] BuildMinimalDocx()
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry("[Content_Types].xml");
                using var sw = new StreamWriter(entry.Open(), Encoding.UTF8);
                sw.Write("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"></Types>");
            }
            return ms.ToArray();
        }

        private static ClaimsPrincipal BuildPrincipal(string userId, params string[] roles)
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userId),
                new("sub", userId)
            };
            foreach (var role in roles)
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
            }
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        }

        private static ActionExecutingContext BuildActionContext(
            string routeTemplate,
            ClaimsPrincipal user,
            string method = "POST")
        {
            var httpContext = new DefaultHttpContext { User = user };
            httpContext.Request.Method = method;
            var actionDescriptor = new ActionDescriptor
            {
                AttributeRouteInfo = new AttributeRouteInfo { Template = routeTemplate }
            };
            var actionContext = new ActionContext(httpContext, new RouteData(), actionDescriptor);
            return new ActionExecutingContext(
                actionContext,
                new List<IFilterMetadata>(),
                new Dictionary<string, object?>(),
                controller: new object());
        }

        private static AppDbContext CreateInMemoryDb()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"stage3_{Guid.NewGuid():N}")
                .Options;
            return new AppDbContext(options);
        }

        [Fact]
        public void KiwifyGatewayAdapter_ignores_metadata_and_custom_fields_max_users()
        {
            using var h = new CheckoutTestHarness();
            var payload = Encoding.UTF8.GetBytes("""
            {
              "order_id": "ord-sec-1",
              "order_status": "paid",
              "webhook_event_type": "order_approved",
              "Customer": { "email": "buyer@example.test", "full_name": "Buyer Test" },
              "Product": { "product_id": "prod-1", "product_name": "Plano Escola" },
              "metadata": { "max_users": 9999 },
              "custom_fields": { "max_users": 8888 }
            }
            """);

            var ev = h.Adapter.Parse(payload);
            Assert.Null(ev.MaxUsers);
        }

        [Fact]
        public async Task ProvisioningService_Fluxo2_blocks_subordinate_and_admin_accounts()
        {
            var opts = new CheckoutOptions
            {
                Kiwify = new KiwifyCheckoutOptions
                {
                    Enabled = true,
                    WebhookToken = CheckoutTestHarness.DefaultSecret,
                    SignatureParam = "signature",
                    HmacAlgorithm = "SHA1"
                },
                Greenn = new GreennCheckoutOptions
                {
                    Enabled = true,
                    WebhookToken = CheckoutTestHarness.DefaultGreennSecret
                },
                ProductPlanMap = """{"prod-escola":"Empresa"}""",
                Retry = new CheckoutRetryOptions { Attempts = 3, DelaySeconds = 60 },
                EmailRetry = new CheckoutEmailRetryOptions { MaxAttempts = 5, InitialDelaySeconds = 30, MaxDelaySeconds = 480 },
                Alert = new CheckoutAlertOptions { WindowSeconds = 60 },
                TokenLifetimeHours = 24,
                FrontendUrl = "https://app.singularsystem.com.br"
            };
            using var h = new CheckoutTestHarness(customOptions: opts);

            var owner = new ApplicationUser
            {
                Id = "owner-1",
                UserName = "owner@example.test",
                Email = "owner@example.test",
                FullName = "Owner",
                IsActive = true
            };
            var sub = new ApplicationUser
            {
                Id = "sub-1",
                UserName = "sub@example.test",
                Email = "sub@example.test",
                FullName = "Subordinate",
                TenantId = "owner-1",
                IsActive = true
            };
            var admin = new ApplicationUser
            {
                Id = "admin-1",
                UserName = "admin@example.test",
                Email = "admin@example.test",
                FullName = "Admin",
                IsActive = true
            };

            if (!await h.RoleManager.RoleExistsAsync("Admin"))
                await h.RoleManager.CreateAsync(new IdentityRole("Admin"));

            Assert.True((await h.UserManager.CreateAsync(owner)).Succeeded);
            Assert.True((await h.UserManager.CreateAsync(sub)).Succeeded);
            Assert.True((await h.UserManager.CreateAsync(admin)).Succeeded);
            Assert.True((await h.UserManager.AddToRoleAsync(admin, "Admin")).Succeeded);

            var subEvent = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-sub",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = sub.Email!,
                ProductId = "prod-escola"
            };

            var subEx = await Assert.ThrowsAsync<CheckoutNonTransientException>(() =>
                h.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(subEvent, sub, true));
            Assert.Equal("SUBORDINATE_ACCOUNT_FORBIDDEN", subEx.FailureCode);

            var adminEvent = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-admin",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = admin.Email!,
                ProductId = "prod-escola"
            };

            var adminEx = await Assert.ThrowsAsync<CheckoutNonTransientException>(() =>
                h.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(adminEvent, admin, true));
            Assert.Equal("ADMIN_ACCOUNT_FORBIDDEN", adminEx.FailureCode);
        }

        [Fact]
        public async Task SubscriptionTransitionService_refund_with_unknown_order_does_not_suspend_via_email_fallback()
        {
            using var h = new CheckoutTestHarness();

            var owner = new ApplicationUser
            {
                Id = "tenant-refund-1",
                UserName = "owner.refund@example.test",
                Email = "owner.refund@example.test",
                FullName = "Refund Owner",
                IsActive = true
            };
            Assert.True((await h.UserManager.CreateAsync(owner)).Succeeded);

            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = owner.Id,
                PlanType = PlanType.Empresa,
                Status = SubscriptionStatus.Active,
                ExternalPaymentId = "real-order-123",
                StartDate = DateTime.UtcNow.AddDays(-10),
                EndDate = DateTime.UtcNow.AddDays(20),
                MaxUsers = 5
            };
            h.Db.PlanSubscriptions.Add(sub);
            await h.Db.SaveChangesAsync();

            var refundEvent = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "unknown-order-999",
                EventType = CheckoutEventType.OrderRefunded,
                BuyerEmail = owner.Email!,
                ProductId = "prod-1"
            };

            var result = await h.TransitionService.SuspendSubscriptionInTransactionAsync(refundEvent);
            Assert.False(result.SubscriptionMatched);

            var persisted = await h.Db.PlanSubscriptions.AsNoTracking().SingleAsync(s => s.ID == sub.ID);
            Assert.Equal(SubscriptionStatus.Active, persisted.Status);
        }

        [Fact]
        public void SubscriptionStatusRules_denies_write_for_active_subscription_past_EndDate()
        {
            var expired = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "t1",
                Status = SubscriptionStatus.Active,
                EndDate = DateTime.UtcNow.AddMinutes(-5)
            };

            var writeDenial = SubscriptionStatusRules.EvaluateDetailed(expired, "POST");
            Assert.NotNull(writeDenial);
            Assert.Equal(PlanErrorCodes.SubscriptionPastDue, writeDenial!.ErrorCode);

            var readDenial = SubscriptionStatusRules.EvaluateDetailed(expired, "GET");
            Assert.Null(readDenial);
        }

        [Fact]
        public async Task SubscriptionStatusLockFilter_exempts_admin_and_neckbook_admin_routes_for_Admin()
        {
            var suspended = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "t1",
                Status = SubscriptionStatus.Suspended
            };
            var filter = new SubscriptionStatusLockFilter(new FakeTenantContext { TenantId = "t1", IsPrivatePlan = true, Subscription = suspended });
            var admin = BuildPrincipal(Guid.NewGuid().ToString(), "Admin");
            var teacher = BuildPrincipal(Guid.NewGuid().ToString(), "Teacher");

            var called1 = false;
            var ctx1 = BuildActionContext("api/v1/admin/subscriptions", admin, "POST");
            await filter.OnActionExecutionAsync(ctx1, () => { called1 = true; return Task.FromResult<ActionExecutedContext>(null!); });
            Assert.True(called1);
            Assert.Null(ctx1.Result);

            var called2 = false;
            var ctx2 = BuildActionContext("api/v1/neckbook/admin/municipalities", admin, "POST");
            await filter.OnActionExecutionAsync(ctx2, () => { called2 = true; return Task.FromResult<ActionExecutedContext>(null!); });
            Assert.True(called2);
            Assert.Null(ctx2.Result);

            var called3 = false;
            var ctx3 = BuildActionContext("api/v1/admin/subscriptions", teacher, "POST");
            await filter.OnActionExecutionAsync(ctx3, () => { called3 = true; return Task.FromResult<ActionExecutedContext>(null!); });
            Assert.False(called3);
            var obj = Assert.IsType<ObjectResult>(ctx3.Result);
            Assert.Equal(StatusCodes.Status403Forbidden, obj.StatusCode);
        }

        [Fact]
        public async Task CheckoutWebhookController_stores_empty_payload_on_invalid_HMAC()
        {
            using var h = new CheckoutTestHarness();
            var rawBody = Encoding.UTF8.GetBytes("""{"order_id":"ord-bad-sig","order_status":"paid"}""");
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Scheme = "https";
            httpContext.Request.Method = "POST";
            httpContext.Request.ContentType = "application/json";
            httpContext.Request.QueryString = new QueryString("?signature=invalid-hex-sig");
            httpContext.Request.Body = new MemoryStream(rawBody);
            httpContext.Request.ContentLength = rawBody.Length;

            h.WebhookController.ControllerContext = new ControllerContext { HttpContext = httpContext };
            var response = await h.WebhookController.Webhook(CancellationToken.None);

            Assert.IsType<UnauthorizedObjectResult>(response);
            var audit = await h.Db.CheckoutAuditEvents.AsNoTracking().SingleAsync();
            Assert.Equal(CheckoutAuditEvent.ResultRejeitado, audit.Result);
            var decrypted = audit.EncryptedPayload is { Length: > 0 }
                ? h.Protector.Unprotect(audit.EncryptedPayload)
                : Array.Empty<byte>();
            Assert.Empty(decrypted);
        }

        [Fact]
        public async Task CheckoutPayloadProtector_and_SendTransactionalEmailJob_round_trip_protected_token()
        {
            using var h = new CheckoutTestHarness();
            var plainToken = "super-secret-first-access-token-123";
            var protectedToken = h.Protector.ProtectToken(plainToken);

            Assert.StartsWith(CheckoutPayloadProtector.ProtectedTokenPrefix, protectedToken, StringComparison.Ordinal);
            Assert.DoesNotContain(plainToken, protectedToken, StringComparison.Ordinal);
            Assert.Equal(plainToken, h.Protector.UnprotectToken(protectedToken));

            var request = new CheckoutEmailDispatchRequest(
                Gateway: "Kiwify",
                ExternalOrderId: "ord-dpv1",
                EmailType: CheckoutEmailType.Welcome,
                RecipientEmail: "newuser@example.test",
                RecipientName: "New User",
                PlanName: "Plano Escola",
                ActivatedAtUtc: DateTime.UtcNow,
                QuotaDocuments: 10,
                MaxUsers: 5,
                FirstAccessToken: protectedToken);

            await h.EmailJob.ExecuteAsync(request);

            var sent = Assert.Single(h.EmailService.SentEmails);
            Assert.Contains(plainToken, sent.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(protectedToken, sent.Body, StringComparison.Ordinal);
        }

        [Fact]
        public void MagicByteFileContentInspector_validates_supported_formats_and_rejects_spoofed_content()
        {
            var inspector = new MagicByteFileContentInspector();
            var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7\n%mock");
            var pngBytes = BuildMinimalValidPng(16, 16);
            var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
            var docxBytes = BuildMinimalDocx();
            var htmlSpoof = Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>");

            Assert.True(inspector.Inspect(new MemoryStream(pdfBytes), ".pdf").IsValid);
            Assert.True(inspector.Inspect(new MemoryStream(pngBytes), ".png").IsValid);
            Assert.True(inspector.Inspect(new MemoryStream(jpegBytes), ".jpg").IsValid);
            Assert.True(inspector.Inspect(new MemoryStream(docxBytes), ".docx").IsValid);

            Assert.False(inspector.Inspect(new MemoryStream(htmlSpoof), ".pdf").IsValid);
            Assert.False(inspector.Inspect(new MemoryStream(htmlSpoof), ".png").IsValid);
            Assert.False(inspector.Inspect(new MemoryStream(htmlSpoof), ".jpg").IsValid);
            Assert.False(inspector.Inspect(new MemoryStream(htmlSpoof), ".docx").IsValid);
        }

        [Fact]
        public async Task IssuerProfileService_UploadLogoAsync_rejects_oversized_early_and_deletes_previous_logo()
        {
            await using var db = CreateInMemoryDb();
            var logoStore = new RecordingIssuerLogoStore();
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Issuer:LogoMaxBytes"] = "1024",
                    ["Issuer:LogoMinWidthPx"] = "100"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<AppDbContext>();
            services.AddSingleton(db);
            using var sp = services.BuildServiceProvider();
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();

            var user = new ApplicationUser
            {
                Id = "issuer-1",
                UserName = "issuer@example.test",
                Email = "issuer@example.test",
                FullName = "Issuer"
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();

            var svc = new IssuerProfileService(db, logoStore, userManager, config, NullLogger<IssuerProfileService>.Instance);

            // Oversized file should fail BEFORE reading into memory
            var oversizedStream = new MemoryStream(new byte[4]);
            var oversized = new FormFile(oversizedStream, 0, 2048, "file", "huge.png")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/png"
            };
            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.UploadLogoAsync(user.Id, oversized));
            Assert.Equal(0, logoStore.SaveCount);

            // First valid PNG upload
            var png = BuildMinimalValidPng(320, 100);
            var file1 = new FormFile(new MemoryStream(png), 0, png.Length, "file", "logo1.png")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/png"
            };
            await svc.UploadLogoAsync(user.Id, file1);
            Assert.Empty(logoStore.DeletedKeys);

            // Second valid PNG upload should delete previous object key
            var file2 = new FormFile(new MemoryStream(png), 0, png.Length, "file", "logo2.png")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/png"
            };
            await svc.UploadLogoAsync(user.Id, file2);
            Assert.Single(logoStore.DeletedKeys);
            Assert.Equal($"logos/{(await db.IssuerProfiles.SingleAsync()).Id}/logo-1.png", logoStore.DeletedKeys[0]);
        }

        [Fact]
        public async Task IBGEController_rejects_invalid_and_traversal_uf_with_400()
        {
            var ctrl = new IBGEController(new FakeIbgeService(), NullLogger<IBGEController>.Instance);

            var r1 = await ctrl.CitiesByUF("..");
            var r2 = await ctrl.CitiesByUF("XX");

            Assert.Contains("BadRequest", r1.GetType().Name, StringComparison.Ordinal);
            Assert.Contains("BadRequest", r2.GetType().Name, StringComparison.Ordinal);
        }

        [Fact]
        public async Task NeckBookBooksController_rejects_traversal_private_plan_and_foreign_owner()
        {
            await using var db = CreateInMemoryDb();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
            services.AddSingleton(db);
            services.AddMemoryCache();
            using var sp = services.BuildServiceProvider();

            var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            await roleManager.CreateAsync(new IdentityRole("Teacher"));

            var userA = new ApplicationUser { Id = "nb-user-a", UserName = "a@example.test", Email = "a@example.test", FullName = "A", State = "SP", City = "Campinas" };
            var userB = new ApplicationUser { Id = "nb-user-b", UserName = "b@example.test", Email = "b@example.test", FullName = "B", State = "RJ", City = "Niterói" };
            Assert.True((await userManager.CreateAsync(userA)).Succeeded);
            Assert.True((await userManager.CreateAsync(userB)).Succeeded);
            Assert.True((await userManager.AddToRoleAsync(userA, "Teacher")).Succeeded);
            Assert.True((await userManager.AddToRoleAsync(userB, "Teacher")).Succeeded);

            var ownership = new InMemoryNeckBookOwnershipStore(sp.GetRequiredService<IMemoryCache>());
            ownership.Register("book-owned-by-b", new NeckBookOwnershipRecord(userB.Id, null, userB.State, userB.City));

            var httpClient = new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)))
            {
                BaseAddress = new Uri("https://neckbook.example.test/")
            };

            var pubServices = new ServiceCollection()
                .AddSingleton<ITenantContext>(new FakeTenantContext { IsPrivatePlan = false })
                .BuildServiceProvider();
            var ctrlPublic = new NeckBookBooksController(
                new StubHttpClientFactory(httpClient),
                userManager,
                db,
                new FakeKeyResolver(),
                new NeckBookPayloadAssembler(),
                NullLogger<NeckBookBooksController>.Instance,
                ownership)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = BuildPrincipal(userA.Id, "Teacher"), RequestServices = pubServices }
                }
            };

            // Path traversal rejected
            var traversal = await ctrlPublic.GetDraft("..");
            Assert.IsType<BadRequestObjectResult>(traversal);

            // Foreign owner rejected
            var foreign = await ctrlPublic.GetDraft("book-owned-by-b");
            var foreignObj = Assert.IsType<ObjectResult>(foreign);
            Assert.Equal(StatusCodes.Status403Forbidden, foreignObj.StatusCode);

            // Private plan non-Admin rejected
            var privServices = new ServiceCollection()
                .AddSingleton<ITenantContext>(new FakeTenantContext { IsPrivatePlan = true })
                .BuildServiceProvider();
            var ctrlPrivate = new NeckBookBooksController(
                new StubHttpClientFactory(httpClient),
                userManager,
                db,
                new FakeKeyResolver(),
                new NeckBookPayloadAssembler(),
                NullLogger<NeckBookBooksController>.Instance,
                ownership)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = BuildPrincipal(userA.Id, "Teacher"), RequestServices = privServices }
                }
            };

            var privResult = await ctrlPrivate.GetDraft("valid-book-id");
            var privObj = Assert.IsType<ObjectResult>(privResult);
            Assert.Equal(StatusCodes.Status403Forbidden, privObj.StatusCode);
        }

        [Fact]
        public async Task TermsController_and_TermsAcceptanceActionFilter_enforce_allowlist_snapshot_and_acceptance()
        {
            await using var db = CreateInMemoryDb();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Legal:TermVersion"] = "1"
            }).Build();

            var term = new Term
            {
                Id = Guid.NewGuid(),
                Key = TermsAcceptanceActionFilter.DefaultTermKey,
                Version = "1",
                Title = "Termo v1",
                Content = "Conteúdo oficial do termo v1",
                ContentFormat = "markdown",
                IsActive = true,
                PublishedAt = DateTime.UtcNow,
                ContentHash = Hashing.Sha256Hex("Conteúdo oficial do termo v1")
            };
            db.Set<Term>().Add(term);
            await db.SaveChangesAsync();

            var userId = Guid.NewGuid();
            var ctrl = new TermsController(db, config)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = BuildPrincipal(userId.ToString(), "Teacher") }
                }
            };

            // Unknown key rejected
            var bad = await ctrl.GetActive("UNKNOWN_TERM_KEY");
            Assert.IsType<BadRequestObjectResult>(bad.Result);

            // Filter blocks before acceptance
            var filter = new TermsAcceptanceActionFilter(db);
            var blockedCtx = BuildActionContext("api/v1/students", BuildPrincipal(userId.ToString(), "Teacher"), "GET");
            var nextCalledBefore = false;
            await filter.OnActionExecutionAsync(blockedCtx, () => { nextCalledBefore = true; return Task.FromResult<ActionExecutedContext>(null!); });
            Assert.False(nextCalledBefore);
            var blockedResult = Assert.IsType<ObjectResult>(blockedCtx.Result);
            Assert.Equal(StatusCodes.Status403Forbidden, blockedResult.StatusCode);
            var body = Assert.IsType<ApiResponse<object>>(blockedResult.Value);
            Assert.Equal(TermsAcceptanceActionFilter.TermsNotAcceptedErrorCode, body.ErrorCode);

            // Accept saves RenderedContentSnapshot
            var acceptRes = await ctrl.AcceptActive(TermsAcceptanceActionFilter.DefaultTermKey, new AcceptActiveTermRequest(true));
            Assert.IsType<NoContentResult>(acceptRes);
            var acceptance = await db.Set<UserTermAcceptance>().SingleAsync(a => a.UserId == userId);
            Assert.Equal(term.Content, acceptance.RenderedContentSnapshot);

            // Filter allows after acceptance
            var allowedCtx = BuildActionContext("api/v1/students", BuildPrincipal(userId.ToString(), "Teacher"), "GET");
            var nextCalledAfter = false;
            await filter.OnActionExecutionAsync(allowedCtx, () => { nextCalledAfter = true; return Task.FromResult<ActionExecutedContext>(null!); });
            Assert.True(nextCalledAfter);
            Assert.Null(allowedCtx.Result);
        }

        [Fact]
        public async Task PEIsController_and_PAEEsController_Delete_calls_DeleteDoc_before_removing_entity_and_validations()
        {
            await using var db = CreateInMemoryDb();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
            services.AddSingleton(db);
            using var sp = services.BuildServiceProvider();

            var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            await roleManager.CreateAsync(new IdentityRole("Teacher"));

            var user = new ApplicationUser
            {
                Id = Guid.NewGuid().ToString(),
                UserName = "delteacher@example.test",
                Email = "delteacher@example.test",
                FullName = "Del Teacher",
                TenantId = "tenant-del",
                State = "SP",
                City = "São Paulo"
            };
            Assert.True((await userManager.CreateAsync(user)).Succeeded);
            Assert.True((await userManager.AddToRoleAsync(user, "Teacher")).Succeeded);

            var student = new Student
            {
                ID = Guid.NewGuid(),
                FullName = "Aluno Teste",
                TenantId = "tenant-del",
                State = "SP",
                City = "São Paulo"
            };
            var pei = new PEI
            {
                ID = Guid.NewGuid(),
                StudentID = student.ID,
                Student = student,
                UserID = user.Id,
                DocumentStatus = Status.None
            };
            var peiValidation = new DocumentValidation
            {
                Id = Guid.NewGuid(),
                DocumentId = pei.ID,
                DocumentType = "pei",
                TokenProtected = "enc"
            };
            db.Students.Add(student);
            db.PEIs.Add(pei);
            db.DocumentValidations.Add(peiValidation);
            await db.SaveChangesAsync();

            bool peiExistedDuringDeleteDoc = false;
            var peiSig = new OrderRecordingSignatureService(() =>
            {
                peiExistedDuringDeleteDoc = db.PEIs.AsNoTracking().Any(p => p.ID == pei.ID);
            });

            var delTenant = new FakeTenantContext { TenantId = "tenant-del", IsPrivatePlan = true };
            var delServices = new ServiceCollection()
                .AddSingleton<ITenantContext>(delTenant)
                .AddSingleton<SingularSystem.Domain.Access.IStudentAccessPolicy>(new StudentAccessPolicy())
                .BuildServiceProvider();

            var peiCtrl = new PEIsController(
                NullLogger<PEIsController>.Instance,
                db,
                null!,
                new FakeUserSummaryFactory(),
                peiSig,
                userManager,
                delTenant)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = BuildPrincipal(user.Id, "Teacher"), RequestServices = delServices }
                }
            };

            var peiDelRes = await peiCtrl.DeletePEIs(pei.ID);
            Assert.IsType<OkObjectResult>(peiDelRes);
            Assert.True(peiSig.WasCalled);
            Assert.True(peiExistedDuringDeleteDoc);
            Assert.False(await db.PEIs.AnyAsync(p => p.ID == pei.ID));
            Assert.False(await db.DocumentValidations.AnyAsync(v => v.DocumentId == pei.ID));

            // PAEE check
            var paee = new PAEE
            {
                ID = Guid.NewGuid(),
                StudentID = student.ID,
                Student = student,
                UserID = user.Id,
                DocumentStatus = Status.None,
                AcademicRecord = "N/A",
                AdditionalObservations = "N/A",
                CompositionOfAssisting = "N/A",
                FollowUp = "N/A",
                MedicalReport = "N/A",
                Medications = "N/A"
            };
            var paeeValidation = new DocumentValidation
            {
                Id = Guid.NewGuid(),
                DocumentId = paee.ID,
                DocumentType = "paee",
                TokenProtected = "enc"
            };
            db.PAEEs.Add(paee);
            db.DocumentValidations.Add(paeeValidation);
            await db.SaveChangesAsync();

            bool paeeExistedDuringDeleteDoc = false;
            var paeeSig = new OrderRecordingSignatureService(() =>
            {
                paeeExistedDuringDeleteDoc = db.PAEEs.AsNoTracking().Any(p => p.ID == paee.ID);
            });

            var notif = new NotificationService(db, NullLogger<NotificationService>.Instance, null!, userManager);
            var paeeCtrl = new PAEEsController(
                db,
                NullLogger<PAEEsController>.Instance,
                notif,
                userManager,
                paeeSig,
                new FakeUserSummaryFactory(),
                delTenant)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = BuildPrincipal(user.Id, "Teacher"), RequestServices = delServices }
                }
            };

            // Note: NotificationService.CreateNotificationAdmins may need SignalR hubContext; swallow only if hubContext is null? Better check!
            // Instead assert DeleteDoc ordering if OK or skip hub null? Wait: let's check if CreateNotificationAdmins handles null hub.
            var paeeDelRes = await paeeCtrl.DeletePAEE(paee.ID);
            Assert.IsType<OkObjectResult>(paeeDelRes);
            Assert.True(paeeSig.WasCalled);
            Assert.True(paeeExistedDuringDeleteDoc);
            Assert.False(await db.PAEEs.AnyAsync(p => p.ID == paee.ID));
            Assert.False(await db.DocumentValidations.AnyAsync(v => v.DocumentId == paee.ID));
        }

        [Fact]
        public void S3ClientFactory_defaults_to_SAEast1_when_region_and_service_url_not_configured()
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["S3BucketAccessKey"] = "test-access-key",
                    ["S3BucketSecretKey"] = "test-secret-key"
                })
                .Build();

            using var client = S3ClientFactory.CreateClient(config);
            Assert.Equal(RegionEndpoint.SAEast1, client.Config.RegionEndpoint);
        }

        [Fact]
        public async Task TenantUserService_ListAsync_clamps_pageSize_to_maximum_50()
        {
            await using var db = CreateInMemoryDb();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
            services.AddSingleton(db);
            using var sp = services.BuildServiceProvider();
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();

            const string tenantId = "tenant-clamp";
            for (var i = 0; i < 60; i++)
            {
                db.Users.Add(new ApplicationUser
                {
                    Id = $"u-{i:00}",
                    UserName = $"u{i}@example.test",
                    Email = $"u{i}@example.test",
                    FullName = $"User {i:00}",
                    TenantId = tenantId,
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow.AddMinutes(-i)
                });
            }
            await db.SaveChangesAsync();

            var svc = new TenantUserService(userManager, new FakePlanService(new PlanSubscription { MaxUsers = 100 }));
            var result = await svc.ListAsync(tenantId, page: 1, pageSize: 500);

            Assert.Equal(60, result.Total);
            Assert.Equal(50, result.Items.Count);
        }
    }
}
