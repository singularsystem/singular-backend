using System;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 7.3: Property 13 — Evento de suspensão sem assinatura correspondente não tem efeito.
    /// Validates: Requirements 6.7
    /// </summary>
    public sealed class SubscriptionTransitionOrphanPropertyTests
    {
        // Feature: migracao-gateway-greenn, Property 13: Evento de suspensão sem assinatura correspondente não tem efeito
        // Validates: Requirements 6.7
        [Fact]
        public void Orphan_suspension_event_never_modifies_existing_subscriptions_or_triggers_side_effects()
        {
            using var harness = new CheckoutTestHarness();

            // Cria uma assinatura existente com identificadores completamente distintos
            var existingSub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "tenant-existing-keep-intact",
                PlanType = PlanType.Standard,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 10,
                MaxUsers = 0,
                ExternalPaymentId = "existing-payment-id-do-not-touch",
                StartDate = DateTime.UtcNow.AddDays(-5),
                EndDate = DateTime.UtcNow.AddDays(25),
                CreatedAt = DateTime.UtcNow.AddDays(-5)
            };
            harness.Db.PlanSubscriptions.Add(existingSub);
            harness.Db.SaveChanges();

            Prop.ForAll(
                Arb.Default.PositiveInt(),
                Arb.Default.PositiveInt(),
                Arb.Default.Byte(),
                (rawOrderNum, rawSubNum, choice) =>
                {
                    var eventType = (choice % 3) switch
                    {
                        0 => CheckoutEventType.OrderRefunded,
                        1 => CheckoutEventType.Chargeback,
                        _ => CheckoutEventType.SubscriptionCanceled
                    };

                    var gateway = ((choice / 3) % 2) == 0 ? "Greenn" : "Kiwify";
                    var orphanOrderId = $"orphan-order-{rawOrderNum.Get}";
                    var orphanSubId = $"orphan-sub-{rawSubNum.Get}";

                    var orphanEvent = new CheckoutEvent
                    {
                        Gateway = gateway,
                        ExternalOrderId = orphanOrderId,
                        ExternalSubscriptionId = orphanSubId,
                        EventType = eventType,
                        CurrentSaleStatus = "refunded",
                        BuyerEmail = $"nobody-{rawOrderNum.Get}@orphan.example.com",
                        BuyerName = "Comprador Orfao"
                    };

                    var result = harness.TransitionService
                        .SuspendSubscriptionInTransactionAsync(orphanEvent)
                        .GetAwaiter()
                        .GetResult();
                    harness.Db.SaveChanges();

                    var reloaded = harness.Db.PlanSubscriptions.Single(s => s.ID == existingSub.ID);

                    var ok = !result.SubscriptionMatched
                        && !result.StateChanged
                        && result.TenantId is null
                        && reloaded.Status == SubscriptionStatus.Active
                        && reloaded.EndDate == existingSub.EndDate
                        && harness.Scheduler.EnqueuedEmails.Count == 0
                        && !harness.Db.RefundRecords.Any();

                    return ok.ToProperty()
                        .Label($"Orphan {gateway}/{eventType} ({orphanOrderId}/{orphanSubId}) must have zero side effects.");
                }).QuickCheckThrowOnFailure();
        }
    }
}
