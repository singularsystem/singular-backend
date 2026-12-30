using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Domain.Access;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Privacy;
using SingularSystem.Domain.Security;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Filters;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Interfaces;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Services.Antifraud;
using Xunit;

namespace SingularSystem.Tests.Security
{
    public sealed class Stage6LgpdAndMfaTests
    {
        private sealed class FakeClinicalAccessGuard : IClinicalAccessGuard
        {
            private readonly AppDbContext _db;
            private readonly bool _allow;
            private readonly ApplicationUser _user;
            private readonly IList<string> _roles;

            public FakeClinicalAccessGuard(AppDbContext db, ApplicationUser user, IList<string> roles, bool allow = true)
            {
                _db = db;
                _user = user;
                _roles = roles;
                _allow = allow;
            }

            public async Task<ClinicalAccessResult> AuthorizeStudentAsync(
                ClaimsPrincipal principal,
                Guid studentId,
                bool ignoreQueryFilters = false,
                CancellationToken ct = default)
            {
                if (!_allow) return ClinicalAccessResult.Deny(403, "Forbidden cross-tenant");
                var query = ignoreQueryFilters ? _db.Students.IgnoreQueryFilters() : _db.Students;
                var student = await query.FirstOrDefaultAsync(s => s.ID == studentId, ct);
                if (student is null) return ClinicalAccessResult.Deny(404, "Student not found");
                return ClinicalAccessResult.Allow(student, _user, _roles);
            }

            public Task<ClinicalAccessResult> AuthorizeDocumentChainAsync(
                ClaimsPrincipal principal,
                Guid studentId,
                Guid? expectedStudentIdOnParent,
                CancellationToken ct = default) =>
                throw new NotImplementedException();

            public IQueryable<Student> ScopeStudentsQuery(
                IQueryable<Student> query,
                ApplicationUser user,
                IList<string> roles,
                ITenantContext? tenant) => query;
        }

        private sealed class FakeStorageCleaner : IDsarStorageCleaner
        {
            public List<string> DeletedKeys { get; } = new();
            public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> objectKeys, CancellationToken cancellationToken = default)
            {
                DeletedKeys.AddRange(objectKeys);
                return Task.FromResult(objectKeys.Count);
            }
        }

        private sealed class FakeSignatureService : ISignatureService
        {
            public List<(Guid Id, string Type)> DeletedDocs { get; } = new();
            public Task<bool> CreateDoc(Guid idDoc, string type) => Task.FromResult(true);
            public Task<bool> DeleteDoc(Guid idDoc, string type)
            {
                DeletedDocs.Add((idDoc, type));
                return Task.FromResult(true);
            }
            public Task<SingularSystem.DTOs.SignatureDocumentDetails?> GetDocumentDetails(string documentToken, bool bypassCooldown = false) => Task.FromResult<SingularSystem.DTOs.SignatureDocumentDetails?>(null);
            public Task<bool> SyncDocument(string documentToken, bool bypassCooldown = false) => Task.FromResult(true);
            public Task SyncPendingDocuments() => Task.CompletedTask;
        }

        private sealed class FakeEmailService : IEmailService
        {
            public List<(string To, string Subject, string Body)> Sent { get; } = new();
            public Task SendEmailAsync(string toEmail, string subject, string body, bool isHtml = true)
            {
                Sent.Add((toEmail, subject, body));
                return Task.CompletedTask;
            }
        }

        private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
        {
            public StaticOptionsMonitor(T value) => CurrentValue = value;
            public T CurrentValue { get; }
            public T Get(string? name) => CurrentValue;
            public IDisposable? OnChange(Action<T, string?> listener) => null;
        }

        private static (AppDbContext Db, UserManager<ApplicationUser> UserManager) CreateDbAndUserManager()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"stage6_{Guid.NewGuid():N}")
                .Options;
            var db = new AppDbContext(options);

            var store = new UserStore<ApplicationUser>(db);
            var idOptions = Options.Create(new IdentityOptions
            {
                Tokens = { AuthenticatorTokenProvider = TokenOptions.DefaultAuthenticatorProvider }
            });
            var userManager = new UserManager<ApplicationUser>(
                store,
                idOptions,
                new PasswordHasher<ApplicationUser>(),
                Array.Empty<IUserValidator<ApplicationUser>>(),
                Array.Empty<IPasswordValidator<ApplicationUser>>(),
                new UpperInvariantLookupNormalizer(),
                new IdentityErrorDescriber(),
                null!,
                NullLogger<UserManager<ApplicationUser>>.Instance);
            userManager.RegisterTokenProvider(
                TokenOptions.DefaultAuthenticatorProvider,
                new AuthenticatorTokenProvider<ApplicationUser>());

            return (db, userManager);
        }

        private static ClaimsPrincipal MakePrincipal(string userId, params string[] roles)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
            claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        }

        [Fact]
        public async Task GuardianConsentService_hashes_document_denies_cross_tenant_and_revokes_with_audit()
        {
            var (db, _) = CreateDbAndUserManager();
            await using var _ = db;

            var student = new Student
            {
                ID = Guid.NewGuid(),
                FullName = "Aluno Teste",
                DateOfBirth = new DateTime(2016, 5, 1),
                Address = "Rua A",
                State = "PI",
                City = "Piripiri",
                NameOfPersonResponsible = "Maria Responsável",
                TenantId = "tenant-a"
            };
            db.Students.Add(student);
            await db.SaveChangesAsync();

            var user = new ApplicationUser { Id = "u-1", UserName = "u1@test.com", Email = "u1@test.com", TenantId = "tenant-a" };
            var audit = new SecurityAuditLogger(db, NullLogger<SecurityAuditLogger>.Instance);
            var service = new GuardianConsentService(db, new FakeClinicalAccessGuard(db, user, new[] { "SchoolAdmin" }), audit);
            var principal = MakePrincipal(user.Id, "SchoolAdmin");

            const string rawCpf = "123.456.789-01";
            var created = await service.RecordConsentAsync(
                principal, student.ID,
                new RecordGuardianConsentRequest(GuardianLegalBases.GuardianConsentArt14, "Maria Silva", "Mãe", rawCpf),
                "127.0.0.1", "TestUA", "trace-1");

            Assert.True(created.Success);
            Assert.Equal(201, created.StatusCode);

            var stored = await db.GuardianConsentRecords.SingleAsync();
            Assert.DoesNotContain("12345678901", stored.GuardianDocumentHash);
            Assert.DoesNotContain(rawCpf, stored.GuardianDocumentHash);
            Assert.Equal(64, stored.GuardianDocumentHash.Length);

            var revoked = await service.RevokeConsentAsync(
                principal, stored.Id,
                new RevokeGuardianConsentRequest("Solicitação formal do responsável."),
                "127.0.0.1", "TestUA", "trace-2");
            Assert.True(revoked.Success);
            Assert.NotNull(revoked.Data!.RevokedAtUtc);

            var auditEvents = await db.SecurityAuditEvents.Select(e => e.EventType).ToListAsync();
            Assert.Contains("GuardianConsentGranted", auditEvents);
            Assert.Contains("GuardianConsentRevoked", auditEvents);

            // Cross-tenant denial
            var deniedService = new GuardianConsentService(db, new FakeClinicalAccessGuard(db, user, new[] { "SchoolAdmin" }, allow: false), audit);
            var denied = await deniedService.ListByStudentAsync(principal, student.ID);
            Assert.False(denied.Success);
            Assert.Equal(403, denied.StatusCode);
        }

        [Fact]
        public async Task DsarService_exports_zip_and_erases_student_in_cascade()
        {
            var (db, userManager) = CreateDbAndUserManager();
            await using var _ = db;

            var user = new ApplicationUser { Id = Guid.NewGuid().ToString(), UserName = "titular@test.com", Email = "titular@test.com", FullName = "Prof Teste", City = "SP", Address = "Rua X" };
            await userManager.CreateAsync(user);

            var student = new Student
            {
                ID = Guid.NewGuid(),
                FullName = "João Menor",
                CPF = "11122233344",
                RG = "999999",
                SUSCard = "888888",
                DateOfBirth = new DateTime(2015, 2, 1),
                Address = "Rua Real 123",
                State = "SP",
                City = "São Paulo",
                NameOfPersonResponsible = "Mãe Real",
                TenantId = user.Id
            };
            var pei = new PEI { ID = Guid.NewGuid(), StudentID = student.ID, DocumentToken = "tok-pei-1", TenantId = user.Id };
            var validation = new DocumentValidation { Id = Guid.NewGuid(), DocumentId = pei.ID, DocumentType = "pei", TokenHash = new byte[] { 1, 2, 3 }, TokenProtected = "prot" };
            var attachment = new Attachment { ID = Guid.NewGuid(), StudentID = student.ID, FileName = "laudo.pdf", S3Key = "students/1/laudo.pdf", S3Bucket = "bucket", Url = "https://example/laudo.pdf" };
            var consent = new GuardianConsentRecord { StudentId = student.ID, TenantId = user.Id, GuardianName = "Mãe Real", GuardianRelationship = "Mãe", GuardianDocumentHash = new string('a', 64), RecordedByUserId = user.Id };

            db.Students.Add(student);
            db.PEIs.Add(pei);
            db.DocumentValidations.Add(validation);
            db.Attachments.Add(attachment);
            db.GuardianConsentRecords.Add(consent);
            await db.SaveChangesAsync();

            var cleaner = new FakeStorageCleaner();
            var sig = new FakeSignatureService();
            var audit = new SecurityAuditLogger(db, NullLogger<SecurityAuditLogger>.Instance);
            var dsar = new DsarService(db, new FakeClinicalAccessGuard(db, user, new[] { "SchoolAdmin" }), cleaner, userManager, sig, audit);
            var principal = MakePrincipal(user.Id, "SchoolAdmin");

            var export = await dsar.ExportStudentDataPackageAsync(principal, student.ID);
            Assert.True(export.Success);
            var zipBytes = dsar.BuildZipPackage(export.Data!);
            using (var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read))
            {
                Assert.NotNull(zip.GetEntry("student-data.json"));
                Assert.NotNull(zip.GetEntry("manifest.json"));
            }

            var selfExport = await dsar.ExportCurrentUserDataAsync(principal);
            Assert.True(selfExport.Success);

            var erased = await dsar.AnonymizeAndEraseStudentAsync(
                principal, student.ID,
                new DsarErasureRequest("Solicitação formal do responsável legal via DPO."));
            Assert.True(erased.Success);
            Assert.Equal(1, erased.Data!.SignatureEnvelopesCancelled);
            Assert.Equal(1, erased.Data.ValidationCodesRemoved);
            Assert.Equal(1, erased.Data.StorageObjectsDeleted);
            Assert.Equal(1, erased.Data.AttachmentsRemoved);
            Assert.Equal(1, erased.Data.ConsentsAnonymized);
            Assert.Contains("students/1/laudo.pdf", cleaner.DeletedKeys);
            Assert.Contains((pei.ID, "pei"), sig.DeletedDocs);

            var anon = await db.Students.IgnoreQueryFilters().SingleAsync(s => s.ID == student.ID);
            Assert.Equal("Titular Anonimizado (LGPD)", anon.FullName);
            Assert.Null(anon.CPF);
            Assert.Null(anon.RG);
            Assert.Null(anon.SUSCard);
            Assert.False(anon.IsActive);
            Assert.Empty(await db.DocumentValidations.ToListAsync());
            Assert.Empty(await db.Attachments.ToListAsync());
        }

        [Fact]
        public async Task AutomatedDecisionNoticeService_sends_Art20_notice_with_order_id_and_dpo_channel()
        {
            var (db, _) = CreateDbAndUserManager();
            await using var _ = db;

            var email = new FakeEmailService();
            var template = new CheckoutEmailService(new CheckoutOptions());
            var auditTrail = new CheckoutAuditTrailService(
                db,
                new SingularSystem.Security.CheckoutPayloadProtector(DataProtectionProvider.Create("test")),
                NullLogger<CheckoutAuditTrailService>.Instance);
            var audit = new SecurityAuditLogger(db, NullLogger<SecurityAuditLogger>.Instance);
            var service = new AutomatedDecisionNoticeService(email, template, auditTrail, NullLogger<AutomatedDecisionNoticeService>.Instance, audit);

            var ev = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ORD-ART20-99",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = "buyer@exemplo.com",
                BuyerName = "Ana Titular",
                ProductId = "prod-std",
                RawEventType = "order_approved",
                CurrentSaleStatus = "paid"
            };

            var decision = new PurchaseBlockDecision(true, Guid.NewGuid(), Guid.NewGuid(), false, DateTime.UtcNow, "blocked_by_prior_refund");
            var sent = await service.NotifyBlockedPurchaseBuyerAsync(ev, decision, Guid.NewGuid());

            Assert.True(sent);
            Assert.Single(email.Sent);
            Assert.Contains("ORD-ART20-99", email.Sent[0].Body);
            Assert.Contains("privacidade@singularsystem.com.br", email.Sent[0].Body);
            Assert.Contains("art. 20", email.Sent[0].Body, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task RetentionCleanupJob_removes_old_logs_and_notifications_but_preserves_immutable_audit_tables()
        {
            var (db, _) = CreateDbAndUserManager();
            await using var _ = db;

            var now = DateTime.UtcNow;
            db.Logs.Add(new Log { ID = Guid.NewGuid(), Source = "UsersController", EntityType = "Auth", Action = "Login", LogLevel = "Info", Message = "old", CreatedAt = now.AddDays(-200), Details = "" });
            db.Logs.Add(new Log { ID = Guid.NewGuid(), Source = "UsersController", EntityType = "Auth", Action = "Login", LogLevel = "Info", Message = "recent", CreatedAt = now.AddDays(-10), Details = "" });
            db.Logs.Add(new Log { ID = Guid.NewGuid(), Source = CheckoutAuditTrailService.LogSource, EntityType = "CheckoutJobExecution", Action = "job", LogLevel = "Info", Message = "checkout-diag", CreatedAt = now.AddDays(-200), Details = "" });
            db.Notifications.Add(new Notification { ID = Guid.NewGuid(), UserID = "u-1", Title = "old", Message = "old", ActionURL = "/dashboard", CreatedAt = now.AddDays(-200) });
            db.Notifications.Add(new Notification { ID = Guid.NewGuid(), UserID = "u-1", Title = "new", Message = "new", ActionURL = "/dashboard", CreatedAt = now.AddDays(-5) });
            db.SecurityAuditEvents.Add(new SecurityAuditEvent { EventType = "LoginSuccess", Outcome = "Success", TimestampUtc = now.AddDays(-400) });
            await db.SaveChangesAsync();

            var job = new RetentionCleanupJob(
                db,
                new StaticOptionsMonitor<CheckoutOptions>(new CheckoutOptions()),
                lgpdRetentionOptions: new StaticOptionsMonitor<RetentionPolicyOptions>(new RetentionPolicyOptions
                {
                    LogsRetentionDays = 180,
                    NotificationsRetentionDays = 180,
                    EnableStudentAutoAnonymization = false
                }));

            var summary = await job.ExecuteWithSummaryAsync();
            Assert.Equal(1, summary.RemovedOperationalLogs);
            Assert.Equal(1, summary.RemovedNotifications);
            Assert.Equal(0, summary.AnonymizedExpiredStudents);
            Assert.Equal(2, await db.Logs.CountAsync()); // recent + checkout diagnostic
            Assert.Single(await db.Notifications.ToListAsync());
            Assert.Single(await db.SecurityAuditEvents.ToListAsync());
        }

        [Fact]
        public async Task MfaService_enforces_Admin_mandatory_2FA_and_validates_TOTP_and_recovery_codes()
        {
            var (db, userManager) = CreateDbAndUserManager();
            await using var _ = db;

            var admin = new ApplicationUser { Id = Guid.NewGuid().ToString(), UserName = "admin@singular.com", Email = "admin@singular.com", FullName = "Admin", City = "SP", Address = "Rua A" };
            var regular = new ApplicationUser { Id = Guid.NewGuid().ToString(), UserName = "prof@singular.com", Email = "prof@singular.com", FullName = "Prof", City = "SP", Address = "Rua B" };
            await userManager.CreateAsync(admin, "Strong#123!");
            await userManager.CreateAsync(regular, "Strong#123!");
            db.Roles.Add(new IdentityRole { Id = "r-admin", Name = "Admin", NormalizedName = "ADMIN" });
            await db.SaveChangesAsync();
            await userManager.AddToRoleAsync(admin, "Admin");

            var audit = new SecurityAuditLogger(db, NullLogger<SecurityAuditLogger>.Instance);
            var mfa = new MfaService(userManager, DataProtectionProvider.Create("stage6-mfa"), audit);

            // Admin setup + enable
            var setup = await mfa.BeginSetupAsync(admin);
            Assert.True(setup.Success);
            Assert.StartsWith("otpauth://totp/", setup.Data!.OtpAuthUri);
            Assert.NotNull(setup.Data.QrCodeDataUri);
            Assert.StartsWith("data:image/svg+xml;base64,", setup.Data.QrCodeDataUri);
            var decodedSvg = System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(setup.Data.QrCodeDataUri["data:image/svg+xml;base64,".Length..]));
            Assert.Contains("<svg", decodedSvg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<script", decodedSvg, StringComparison.OrdinalIgnoreCase);

            var validCode = ComputeTotp(setup.Data!.SharedKey);
            var enable = await mfa.EnableAsync(admin, new[] { "Admin" }, validCode);
            Assert.True(enable.Success, $"{enable.ErrorCode}: {enable.Message}");
            Assert.Equal(10, enable.Data!.RecoveryCodes.Count);

            // Admin cannot disable
            var blockedDisable = await mfa.DisableAsync(admin, new[] { "Admin" }, "Strong#123!");
            Assert.False(blockedDisable.Success);
            Assert.Equal(403, blockedDisable.StatusCode);
            Assert.Equal("MFA_REQUIRED_FOR_ADMIN", blockedDisable.ErrorCode);

            // Challenge token + TOTP & recovery code login verification
            var challenge = mfa.CreateLoginChallengeToken(admin);
            Assert.True(mfa.TryValidateLoginChallengeToken(challenge, out var challengeUserId));
            Assert.Equal(admin.Id, challengeUserId);
            Assert.True(await mfa.VerifyLoginCodeAsync(admin, validCode, null));
            Assert.True(await mfa.VerifyLoginCodeAsync(admin, null, enable.Data.RecoveryCodes[0]));
            Assert.False(await mfa.VerifyLoginCodeAsync(admin, "000000", null));

            // Opt-in regular user can enable and disable with password
            var regSetup = await mfa.BeginSetupAsync(regular);
            var regCode = ComputeTotp(regSetup.Data!.SharedKey);
            Assert.True((await mfa.EnableAsync(regular, new[] { "Teacher" }, regCode)).Success);
            Assert.True((await mfa.DisableAsync(regular, new[] { "Teacher" }, "Strong#123!")).Success);
            Assert.False(regular.TwoFactorEnabled);
        }

        private static string ComputeTotp(string base32Secret)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
            var cleaned = base32Secret.Replace(" ", "").TrimEnd('=').ToUpperInvariant();
            var bits = 0;
            var value = 0;
            var keyBytes = new List<byte>();
            foreach (var c in cleaned)
            {
                var idx = alphabet.IndexOf(c);
                if (idx < 0) continue;
                value = (value << 5) | idx;
                bits += 5;
                if (bits >= 8)
                {
                    keyBytes.Add((byte)((value >> (bits - 8)) & 0xFF));
                    bits -= 8;
                }
            }

            var timestep = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
            var counter = BitConverter.GetBytes(timestep);
            if (BitConverter.IsLittleEndian) Array.Reverse(counter);

            using var hmac = new System.Security.Cryptography.HMACSHA1(keyBytes.ToArray());
            var hash = hmac.ComputeHash(counter);
            var offset = hash[^1] & 0x0F;
            var binary = ((hash[offset] & 0x7F) << 24)
                         | ((hash[offset + 1] & 0xFF) << 16)
                         | ((hash[offset + 2] & 0xFF) << 8)
                         | (hash[offset + 3] & 0xFF);
            return (binary % 1_000_000).ToString("D6");
        }

        [Fact]
        public async Task AdminMfaEnforcementActionFilter_blocks_Admin_without_2FA_except_mfa_routes()
        {
            var (db, userManager) = CreateDbAndUserManager();
            await using var _ = db;

            var admin = new ApplicationUser { Id = Guid.NewGuid().ToString(), UserName = "admin2@singular.com", Email = "admin2@singular.com", TwoFactorEnabled = false, City = "SP", Address = "Rua A" };
            await userManager.CreateAsync(admin);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Mfa:EnforceAdminMfa"] = "true" })
                .Build();
            var filter = new AdminMfaEnforcementActionFilter(userManager, config);

            ActionExecutingContext MakeCtx(string template)
            {
                var http = new DefaultHttpContext { User = MakePrincipal(admin.Id, "Admin") };
                var desc = new ActionDescriptor { AttributeRouteInfo = new AttributeRouteInfo { Template = template } };
                var ac = new ActionContext(http, new RouteData(), desc);
                return new ActionExecutingContext(ac, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());
            }

            var blockedCtx = MakeCtx("api/v1/admin/tenants");
            await filter.OnActionExecutionAsync(blockedCtx, () => Task.FromResult(new ActionExecutedContext(blockedCtx, new List<IFilterMetadata>(), new object())));
            var obj = Assert.IsType<ObjectResult>(blockedCtx.Result);
            Assert.Equal(403, obj.StatusCode);
            Assert.Equal(AdminMfaEnforcementActionFilter.MfaSetupRequiredErrorCode, Assert.IsType<ApiResponse<object>>(obj.Value).ErrorCode);

            var allowedCtx = MakeCtx("api/v1/users/mfa/setup");
            var nextCalled = false;
            await filter.OnActionExecutionAsync(allowedCtx, () =>
            {
                nextCalled = true;
                return Task.FromResult(new ActionExecutedContext(allowedCtx, new List<IFilterMetadata>(), new object()));
            });
            Assert.True(nextCalled);
            Assert.Null(allowedCtx.Result);
        }
    }
}
