using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.Admin
{
    public sealed class ReuseCancelledTenantPropertyTests
    {
        private static readonly PlanType[] PaidPlans = { PlanType.Standard, PlanType.Golden, PlanType.Empresa };

        private sealed class ThrowingAdminAuditService : IAdminAuditService
        {
            public void Append(string actorUserId, string actorEmail, string tenantId, string action, object? before, object? after, string reason, string correlationId)
                => throw new InvalidOperationException("Simulated audit append failure");

            public Task AppendAndSaveAsync(string actorUserId, string actorEmail, string tenantId, string action, object? before, object? after, string? reason, string correlationId, CancellationToken ct = default)
                => throw new InvalidOperationException("Simulated audit failure");

            public Task<(IReadOnlyList<AdminAuditEventDto> Items, int Total)> QueryAsync(string? tenantId, string? actorUserId, string? action, DateTime? fromUtc, DateTime? toUtc, int page, int pageSize, CancellationToken ct = default)
                => throw new NotImplementedException();

            public Task<IReadOnlyList<AdminAuditEventDto>> GetRecentForTenantAsync(string tenantId, int take, CancellationToken ct = default)
                => throw new NotImplementedException();
        }

        // Feature: modulo-5-painel-admin-plataforma, Property 9: Reaproveitamento de titular Cancelled não duplica usuário
        // Validates: Requirements 5.5
        [Property(MaxTest = 100)]
        public Property Reusing_Cancelled_owner_never_duplicates_user_preserves_password_and_creates_single_Active_subscription(
            PositiveInt cancelledCountSeed,
            PositiveInt targetPlanSeed)
        {
            using var fx = new AdminServiceTestFixture();

            var cancelledCount = (cancelledCountSeed.Get % 3) + 1;
            var targetPlan = PaidPlans[targetPlanSeed.Get % PaidPlans.Length];

            var admin = fx.CreateUser("admin-reuse", "admin@singularsystem.com.br", "Admin", null);
            var originalId = "cancelled-owner-1";
            var email = "retornando@exemplo.com";
            var owner = fx.CreateUser(originalId, email, "Titular Anterior", null);
            var originalPasswordHash = owner.PasswordHash;

            for (var i = 0; i < cancelledCount; i++)
            {
                fx.Db.PlanSubscriptions.Add(new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = originalId,
                    PlanType = PlanType.Standard,
                    Status = SubscriptionStatus.Cancelled,
                    QuotaDocuments = 5,
                    MaxUsers = 0,
                    StartDate = DateTime.UtcNow.AddDays(-60 + i),
                    EndDate = DateTime.UtcNow.AddDays(-30 + i),
                    CreatedAt = DateTime.UtcNow.AddDays(-60 + i)
                });
            }
            fx.Db.SaveChanges();

            var result = fx.Service.CreateAsync(
                new CreateTenantRequest(
                    Email: email,
                    BuyerName: "Titular Retorno",
                    PlanType: targetPlan,
                    StartDate: DateTime.UtcNow,
                    EndDate: DateTime.UtcNow.AddMonths(1),
                    QuotaDocuments: null,
                    MaxUsers: null,
                    Reason: "Cliente retornou após cancelamento anterior via boleto manual."),
                admin.Id,
                "corr-reuse").GetAwaiter().GetResult();

            var userCountForEmail = fx.Db.Users.IgnoreQueryFilters().AsNoTracking()
                .Count(u => u.NormalizedEmail == email.ToUpperInvariant());
            var reloadedOwner = fx.UserManager.FindByIdAsync(originalId).GetAwaiter().GetResult()!;
            var subs = fx.Db.PlanSubscriptions.AsNoTracking()
                .Where(s => s.TenantId == originalId)
                .ToList();

            var activeSubs = subs.Count(s => s.Status == SubscriptionStatus.Active);
            var cancelledSubs = subs.Count(s => s.Status == SubscriptionStatus.Cancelled);
            var expectedRoles = new RoleProvisioningRule().RolesFor(targetPlan).OrderBy(r => r).ToArray();
            var actualRoles = fx.UserManager.GetRolesAsync(reloadedOwner).GetAwaiter().GetResult().OrderBy(r => r).ToArray();

            var tenantIdPreserved = result.Tenant.TenantId == originalId;
            var passwordUnchanged = reloadedOwner.PasswordHash == originalPasswordHash;
            var noWelcomeEmail = !result.FirstAccessEmailSent && fx.EmailService!.SentEmails.Count == 0;
            var nonEmpresaTenantNull = targetPlan == PlanType.Empresa
                ? reloadedOwner.TenantId == originalId
                : reloadedOwner.TenantId is null;

            return (userCountForEmail == 1 &&
                    tenantIdPreserved &&
                    passwordUnchanged &&
                    activeSubs == 1 &&
                    cancelledSubs == cancelledCount &&
                    expectedRoles.SequenceEqual(actualRoles) &&
                    noWelcomeEmail &&
                    nonEmpresaTenantNull).ToProperty()
                .Label($"target={targetPlan}, users={userCountForEmail}, active={activeSubs}, cancelled={cancelledSubs}");
        }

        [Fact]
        public async Task CreateAsync_returns_400_with_invalidFields_for_malformed_email_Publico_and_invalid_dates()
        {
            using var fx = new AdminServiceTestFixture();
            var admin = fx.CreateUser("admin-val", "admin@singularsystem.com.br", "Admin", null);
            var now = DateTime.UtcNow;

            var ex = await Assert.ThrowsAsync<AdminOperationException>(() =>
                fx.Service.CreateAsync(
                    new CreateTenantRequest(
                        Email: "email-invalido",
                        BuyerName: "Nome",
                        PlanType: PlanType.Publico,
                        StartDate: now,
                        EndDate: now.AddMinutes(-5),
                        QuotaDocuments: null,
                        MaxUsers: null,
                        Reason: "curto"),
                    admin.Id,
                    "corr-val"));

            Assert.Equal(400, ex.StatusCode);
            var json = JsonSerializer.Serialize(ex.Details);
            Assert.Contains("email", json);
            Assert.Contains("planType", json);
            Assert.Contains("endDate", json);
            Assert.Contains("reason", json);
        }

        [Theory]
        [InlineData(SubscriptionStatus.Active)]
        [InlineData(SubscriptionStatus.PastDue)]
        [InlineData(SubscriptionStatus.Suspended)]
        public async Task CreateAsync_returns_409_when_email_has_Active_PastDue_or_Suspended_subscription(SubscriptionStatus status)
        {
            using var fx = new AdminServiceTestFixture();
            var admin = fx.CreateUser("admin-409", "admin@singularsystem.com.br", "Admin", null);
            var existing = fx.CreateUser("t-exist", "existente@ex.com", "Existente", null);

            fx.Db.PlanSubscriptions.Add(new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = existing.Id,
                PlanType = PlanType.Standard,
                Status = status,
                QuotaDocuments = 5,
                MaxUsers = 0,
                StartDate = DateTime.UtcNow.AddDays(-5),
                CreatedAt = DateTime.UtcNow.AddDays(-5)
            });
            await fx.Db.SaveChangesAsync();

            var ex = await Assert.ThrowsAsync<AdminOperationException>(() =>
                fx.Service.CreateAsync(
                    new CreateTenantRequest(
                        "existente@ex.com", "Outro Nome", PlanType.Golden,
                        DateTime.UtcNow, null, null, null,
                        "Tentativa duplicada para e-mail com assinatura vigente."),
                    admin.Id,
                    "corr-409"));

            Assert.Equal(409, ex.StatusCode);
            Assert.Equal("EMAIL_ALREADY_SUBSCRIBED", ex.ErrorCode);
            Assert.Single(await fx.Db.PlanSubscriptions.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task CreateAsync_rolls_back_user_and_subscription_when_audit_event_fails()
        {
            using var fx = new AdminServiceTestFixture();
            var admin = fx.CreateUser("admin-rb", "admin@singularsystem.com.br", "Admin", null);

            var svcWithFailingAudit = new AdminSubscriptionService(
                fx.Db,
                fx.UserManager,
                fx.RoleManager,
                new RoleProvisioningRule(),
                new SubscriptionTransitionCore(),
                new ThrowingAdminAuditService(),
                fx.Reader,
                new CapturingLogger<AdminSubscriptionService>(),
                null,
                null);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                svcWithFailingAudit.CreateAsync(
                    new CreateTenantRequest(
                        "rollback@exemplo.com", "Rollback Teste", PlanType.Standard,
                        DateTime.UtcNow, null, null, null,
                        "Criação que deve sofrer rollback completo por falha na auditoria."),
                    admin.Id,
                    "corr-rb"));

            Assert.Null(await fx.UserManager.FindByEmailAsync("rollback@exemplo.com"));
            Assert.Empty(await fx.Db.PlanSubscriptions.AsNoTracking().ToListAsync());
            Assert.Empty(await fx.Db.AdminAuditEvents.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task CreateAsync_keeps_subscription_when_first_access_email_fails_and_records_failure_event()
        {
            using var fx = new AdminServiceTestFixture(withFailingEmail: true);
            var admin = fx.CreateUser("admin-em", "admin@singularsystem.com.br", "Admin", null);

            var res = await fx.Service.CreateAsync(
                new CreateTenantRequest(
                    "novo.falhaemail@exemplo.com", "Novo Titular", PlanType.Standard,
                    DateTime.UtcNow, null, null, null,
                    "Criação manual cujo envio de e-mail falhará pós-commit."),
                admin.Id,
                "corr-em");

            Assert.False(res.FirstAccessEmailSent);
            Assert.Equal(SubscriptionStatus.Active, res.Tenant.Status);

            var events = await fx.Db.AdminAuditEvents.AsNoTracking()
                .Where(e => e.TenantId == res.Tenant.TenantId)
                .OrderBy(e => e.OccurredAtUtc)
                .ToListAsync();
            Assert.Equal(2, events.Count);
            Assert.Contains(events, e => e.Action == "CreateTenant");
            Assert.Contains(events, e => e.Action == "FirstAccessEmailFailed");
        }
    }
}
