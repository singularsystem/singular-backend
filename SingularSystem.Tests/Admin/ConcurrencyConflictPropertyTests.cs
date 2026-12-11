using System;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.Admin
{
    public sealed class ConcurrencyConflictPropertyTests
    {
        // Feature: modulo-5-painel-admin-plataforma, Property 12: Concorrência nunca perde a alteração aceita
        // Validates: Requirements 13.3, 13.4
        [Property(MaxTest = 100)]
        public Property Stale_ConcurrencyStamp_is_rejected_with_409_whether_rotated_by_panel_job_or_webhook(
            PositiveInt competitorSeed,
            PositiveInt quotaSeed)
        {
            using var fx = new AdminServiceTestFixture();

            var admin = fx.CreateUser("admin-c12", "admin@singularsystem.com.br", "Admin", null);
            var tenantId = "tenant-c12";
            fx.CreateUser(tenantId, "c12@exemplo.com", "Titular C12", null);

            var now = DateTime.UtcNow;
            var competitorKind = competitorSeed.Get % 3; // 0 = another panel call, 1 = expiration job, 2 = webhook transition
            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = tenantId,
                PlanType = PlanType.Standard,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 5,
                MaxUsers = 0,
                ExternalPaymentId = "ord-c12-1",
                StartDate = now.AddDays(-20),
                EndDate = competitorKind == 1 ? now.AddDays(-1) : now.AddDays(30),
                CreatedAt = now.AddDays(-20)
            };
            fx.Db.PlanSubscriptions.Add(sub);
            fx.Db.SaveChanges();

            var staleStamp = fx.Reader.GetDetailAsync(tenantId).GetAwaiter().GetResult()!.Current.ConcurrencyStamp;

            // Competitor modifies the subscription and rotates ConcurrencyStamp
            int? expectedAcceptedQuota = null;
            SubscriptionStatus expectedAcceptedStatus;

            if (competitorKind == 0)
            {
                var acceptedQuota = 10 + (quotaSeed.Get % 40);
                var firstRes = fx.Service.ChangeQuotaAsync(
                    tenantId,
                    new ChangeQuotaRequest(acceptedQuota, 0, "Primeira alteração aceita pelo painel.", staleStamp),
                    admin.Id,
                    "corr-1").GetAwaiter().GetResult();
                expectedAcceptedQuota = firstRes.Tenant.QuotaDocuments;
                expectedAcceptedStatus = firstRes.Tenant.Status;
            }
            else if (competitorKind == 1)
            {
                var expSvc = new SubscriptionExpirationService(
                    fx.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
                    new CapturingLogger<SubscriptionExpirationService>());
                expSvc.ProcessExpirationsCoreAsync(fx.Db, now).GetAwaiter().GetResult();
                expectedAcceptedQuota = 5;
                expectedAcceptedStatus = SubscriptionStatus.PastDue;
            }
            else
            {
                var planRes = new CheckoutProductPlanResolver(fx.Db, Microsoft.Extensions.Options.Options.Create(new Configuration.CheckoutOptions()));
                var transSvc = new SubscriptionTransitionService(
                    fx.Db,
                    fx.UserManager,
                    planRes,
                    new CapturingLogger<SubscriptionTransitionService>());
                transSvc.SuspendSubscriptionInTransactionAsync(new CheckoutEvent
                {
                    Gateway = "Kiwify",
                    ExternalOrderId = "ord-c12-1",
                    EventType = CheckoutEventType.OrderRefunded,
                    BuyerEmail = "c12@exemplo.com"
                }).GetAwaiter().GetResult();
                fx.Db.SaveChanges();
                expectedAcceptedQuota = 5;
                expectedAcceptedStatus = SubscriptionStatus.Suspended;
            }

            // Second panel caller sends the stale ConcurrencyStamp -> MUST fail with 409 CONCURRENT_MODIFICATION
            var secondQuota = 999;
            try
            {
                fx.Service.ChangeQuotaAsync(
                    tenantId,
                    new ChangeQuotaRequest(secondQuota, 0, "Segunda alteração com token desatualizado.", staleStamp),
                    admin.Id,
                    "corr-2").GetAwaiter().GetResult();
                return false.ToProperty().Label("Expected 409 CONCURRENT_MODIFICATION");
            }
            catch (AdminOperationException ex)
            {
                var persisted = fx.Db.PlanSubscriptions.AsNoTracking().SingleAsync(s => s.ID == sub.ID).GetAwaiter().GetResult();
                var rejectedProperly = ex.StatusCode == 409 && ex.ErrorCode == "CONCURRENT_MODIFICATION";
                var statePreserved = persisted.QuotaDocuments == expectedAcceptedQuota &&
                                     persisted.Status == expectedAcceptedStatus;

                return (rejectedProperly && statePreserved).ToProperty()
                    .Label($"competitor={competitorKind}, code={ex.ErrorCode}, quota={persisted.QuotaDocuments}, status={persisted.Status}");
            }
        }
    }
}
