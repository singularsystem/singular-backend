using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 7.2: Testes unitários de <c>StateChanged</c>, gating de e-mail de suspensão,
    /// ordem de localização por gateway (Greenn vs Kiwify) e ramo <c>SubscriptionCanceled</c> por <c>CurrentSaleStatus</c>.
    /// Validates: Requirements 4.6, 6.3, 6.8, 6.19, 6.21
    /// </summary>
    public sealed class SubscriptionTransitionStateChangedTests
    {
        [Theory]
        [InlineData(SubscriptionStatus.Active, true)]
        [InlineData(SubscriptionStatus.PastDue, true)]
        [InlineData(SubscriptionStatus.Suspended, false)]
        public async Task SuspendSubscription_sets_StateChanged_only_when_status_actually_transitions(
            SubscriptionStatus initialStatus,
            bool expectedStateChanged)
        {
            using var harness = new CheckoutTestHarness();

            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "tenant-sc-1",
                PlanType = PlanType.Standard,
                Status = initialStatus,
                QuotaDocuments = 5,
                MaxUsers = 0,
                ExternalPaymentId = "contract-613756",
                StartDate = DateTime.UtcNow.AddDays(-3),
                EndDate = DateTime.UtcNow.AddDays(27),
                CreatedAt = DateTime.UtcNow.AddDays(-3)
            };
            harness.Db.PlanSubscriptions.Add(sub);
            await harness.Db.SaveChangesAsync();

            var result = await harness.TransitionService.SuspendSubscriptionInTransactionAsync(new CheckoutEvent
            {
                Gateway = "Greenn",
                ExternalOrderId = "sale-10900019",
                ExternalSubscriptionId = "contract-613756",
                EventType = CheckoutEventType.OrderRefunded,
                BuyerEmail = "cliente@example.com"
            });

            Assert.True(result.SubscriptionMatched);
            Assert.Equal(expectedStateChanged, result.StateChanged);
            Assert.Equal(SubscriptionStatus.Suspended, sub.Status);
        }

        [Fact]
        public async Task SuspendSubscription_returns_StateChanged_false_when_no_subscription_matches()
        {
            using var harness = new CheckoutTestHarness();

            var result = await harness.TransitionService.SuspendSubscriptionInTransactionAsync(new CheckoutEvent
            {
                Gateway = "Greenn",
                ExternalOrderId = "missing-order",
                ExternalSubscriptionId = "missing-contract",
                EventType = CheckoutEventType.OrderRefunded,
                BuyerEmail = "missing@example.com"
            });

            Assert.False(result.SubscriptionMatched);
            Assert.False(result.StateChanged);
        }

        [Fact]
        public async Task LocateSubscription_Greenn_checks_ExternalSubscriptionId_before_ExternalOrderId_avoiding_collision()
        {
            using var harness = new CheckoutTestHarness();

            // Assinatura A (outro cliente) cujo ExternalPaymentId coincide numericamente com o sale.id do evento de B
            var subA = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "tenant-A",
                PlanType = PlanType.Standard,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 5,
                ExternalPaymentId = "999999",
                StartDate = DateTime.UtcNow.AddDays(-10),
                EndDate = DateTime.UtcNow.AddDays(20),
                CreatedAt = DateTime.UtcNow.AddDays(-10)
            };

            // Assinatura B (cliente real do evento) com ExternalPaymentId = contract.id (777777)
            var subB = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "tenant-B",
                PlanType = PlanType.Golden,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 0,
                ExternalPaymentId = "777777",
                StartDate = DateTime.UtcNow.AddDays(-5),
                EndDate = DateTime.UtcNow.AddDays(25),
                CreatedAt = DateTime.UtcNow.AddDays(-5)
            };

            harness.Db.PlanSubscriptions.AddRange(subA, subB);
            await harness.Db.SaveChangesAsync();

            var result = await harness.TransitionService.SuspendSubscriptionInTransactionAsync(new CheckoutEvent
            {
                Gateway = "Greenn",
                ExternalOrderId = "999999",       // coincide com ExternalPaymentId de subA!
                ExternalSubscriptionId = "777777", // pertence a subB
                EventType = CheckoutEventType.OrderRefunded
            });
            await harness.Db.SaveChangesAsync();

            Assert.True(result.SubscriptionMatched);
            Assert.True(result.StateChanged);
            Assert.Equal("tenant-B", result.TenantId);
            Assert.Equal(SubscriptionStatus.Active, subA.Status);
            Assert.Equal(SubscriptionStatus.Suspended, subB.Status);
        }

        [Fact]
        public async Task LocateSubscription_Kiwify_preserves_ExternalOrderId_before_ExternalSubscriptionId_order()
        {
            using var harness = new CheckoutTestHarness();

            var subByOrder = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "tenant-kiwify-order",
                PlanType = PlanType.Standard,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 5,
                ExternalPaymentId = "kiw-ord-111",
                StartDate = DateTime.UtcNow.AddDays(-5),
                EndDate = DateTime.UtcNow.AddDays(25),
                CreatedAt = DateTime.UtcNow.AddDays(-5)
            };
            var subBySub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "tenant-kiwify-sub",
                PlanType = PlanType.Golden,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 0,
                ExternalPaymentId = "kiw-sub-222",
                StartDate = DateTime.UtcNow.AddDays(-5),
                EndDate = DateTime.UtcNow.AddDays(25),
                CreatedAt = DateTime.UtcNow.AddDays(-5)
            };

            harness.Db.PlanSubscriptions.AddRange(subByOrder, subBySub);
            await harness.Db.SaveChangesAsync();

            var result = await harness.TransitionService.SuspendSubscriptionInTransactionAsync(new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "kiw-ord-111",
                ExternalSubscriptionId = "kiw-sub-222",
                EventType = CheckoutEventType.OrderRefunded
            });
            await harness.Db.SaveChangesAsync();

            Assert.True(result.SubscriptionMatched);
            Assert.Equal("tenant-kiwify-order", result.TenantId);
            Assert.Equal(SubscriptionStatus.Suspended, subByOrder.Status);
            Assert.Equal(SubscriptionStatus.Active, subBySub.Status);
        }

        [Fact]
        public async Task ProcessJob_enqueues_suspension_email_only_when_StateChanged_is_true()
        {
            using var harness = new CheckoutTestHarness();

            // Provisiona usuário + assinatura Active via Kiwify
            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "tenant-email-gate",
                PlanType = PlanType.Standard,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 5,
                ExternalPaymentId = "ord-gate-1",
                StartDate = DateTime.UtcNow.AddDays(-2),
                EndDate = DateTime.UtcNow.AddDays(28),
                CreatedAt = DateTime.UtcNow.AddDays(-2)
            };
            harness.Db.PlanSubscriptions.Add(sub);
            await harness.Db.SaveChangesAsync();

            // 1º evento suspende (Active -> Suspended): StateChanged = true -> enfileira 1 e-mail
            var payload1 = Encoding.UTF8.GetBytes("{\"webhook_event_type\":\"order_refunded\",\"order_id\":\"ord-gate-1\",\"Customer\":{\"email\":\"gate@example.com\"}}");
            var audit1 = await harness.AuditTrail.RecordReceptionAsync("Kiwify", "ord-gate-1", "order_refunded", null, "aceito", payload1);
            await harness.ProcessJob.ExecuteAsync(audit1.Id, "job-gate-1");

            Assert.Single(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Suspension);

            // 2º evento distinto na mesma assinatura já Suspended: StateChanged = false -> NÃO enfileira outro e-mail
            var payload2 = Encoding.UTF8.GetBytes("{\"webhook_event_type\":\"subscription_canceled\",\"order_id\":\"ord-gate-2\",\"subscription_id\":\"ord-gate-1\",\"Customer\":{\"email\":\"gate@example.com\"}}");
            var audit2 = await harness.AuditTrail.RecordReceptionAsync("Kiwify", "ord-gate-2", "subscription_canceled", null, "aceito", payload2);
            await harness.ProcessJob.ExecuteAsync(audit2.Id, "job-gate-2");

            Assert.Single(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Suspension);
        }

        [Theory]
        [InlineData("refunded", SubscriptionStatus.Suspended, 1)]
        [InlineData("REFUNDED", SubscriptionStatus.Suspended, 1)]
        [InlineData("paid", SubscriptionStatus.Active, 0)]
        [InlineData(null, SubscriptionStatus.Active, 0)]
        [InlineData("unknown_status", SubscriptionStatus.Active, 0)]
        public async Task ProcessJob_Greenn_SubscriptionCanceled_suspends_only_when_CurrentSaleStatus_is_refunded(
            string? saleStatus,
            SubscriptionStatus expectedStatus,
            int expectedEmails)
        {
            using var harness = new CheckoutTestHarness();
            var job = harness.ProcessJob;

            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "tenant-greenn-cancel",
                PlanType = PlanType.Standard,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 5,
                ExternalPaymentId = "613905",
                StartDate = DateTime.UtcNow.AddDays(-2),
                EndDate = DateTime.UtcNow.AddDays(28),
                CreatedAt = DateTime.UtcNow.AddDays(-2)
            };
            harness.Db.PlanSubscriptions.Add(sub);
            await harness.Db.SaveChangesAsync();

            var statusJson = saleStatus is null ? "" : $",\"status\":\"{saleStatus}\"";
            var json = $"{{\"type\":\"contract\",\"event\":\"contractUpdated\",\"oldStatus\":\"processing\",\"currentStatus\":\"canceled\",\"currentSale\":{{\"id\":10905115{statusJson}}},\"contract\":{{\"id\":613905}},\"client\":{{\"email\":\"cancel@example.com\",\"name\":\"Teste\"}}}}";
            var audit = await harness.AuditTrail.RecordReceptionAsync("Greenn", "10905115", "subscription_canceled", null, "aceito", Encoding.UTF8.GetBytes(json));

            await job.ExecuteAsync(audit.Id, "job-greenn-cancel");

            var reloaded = harness.Db.PlanSubscriptions.Single(s => s.ID == sub.ID);
            Assert.Equal(expectedStatus, reloaded.Status);
            Assert.Equal(expectedEmails, harness.Scheduler.EnqueuedEmails.Count(e => e.EmailType == CheckoutEmailType.Suspension));
            Assert.Empty(harness.Db.RefundRecords);
        }

        [Fact]
        public async Task ProcessJob_Kiwify_SubscriptionCanceled_still_suspends_immediately()
        {
            using var harness = new CheckoutTestHarness();

            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "tenant-kiwify-cancel",
                PlanType = PlanType.Standard,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 5,
                ExternalPaymentId = "kiw-cancel-1",
                StartDate = DateTime.UtcNow.AddDays(-2),
                EndDate = DateTime.UtcNow.AddDays(28),
                CreatedAt = DateTime.UtcNow.AddDays(-2)
            };
            harness.Db.PlanSubscriptions.Add(sub);
            await harness.Db.SaveChangesAsync();

            var payload = Encoding.UTF8.GetBytes("{\"webhook_event_type\":\"subscription_canceled\",\"order_id\":\"kiw-cancel-1\",\"Customer\":{\"email\":\"kiw@example.com\"}}");
            var audit = await harness.AuditTrail.RecordReceptionAsync("Kiwify", "kiw-cancel-1", "subscription_canceled", null, "aceito", payload);
            await harness.ProcessJob.ExecuteAsync(audit.Id, "job-kiw-cancel");

            var reloaded = harness.Db.PlanSubscriptions.Single(s => s.ID == sub.ID);
            Assert.Equal(SubscriptionStatus.Suspended, reloaded.Status);
            Assert.Single(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Suspension);
        }
    }
}
