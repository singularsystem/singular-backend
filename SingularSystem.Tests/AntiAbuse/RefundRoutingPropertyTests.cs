using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class RefundRoutingPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 17: Roteamento de eventos de reembolso/chargeback tem exatamente três desfechos consistentes e idempotentes
        // Validates: Requirements 4.1, 4.3, 4.5, 11.1, 11.2, 11.3, 11.4, 11.5, 11.6, 11.7, 11.8, 11.9, 11.10, 11.11, 11.12, 11.13, 11.15
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(RoutingCaseArb) })]
        public Property Refund_or_chargeback_routes_into_exactly_three_consistent_idempotent_outcomes(RoutingCase testCase)
        {
            using var harness = new CheckoutTestHarness();
            var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
            var options = new CheckoutOptions
            {
                Kiwify = harness.Options.Kiwify,
                HashCpfSecret = "segredo-p17-teste",
                Chargeback = new CheckoutChargebackOptions { CountsForBlock = true }
            };
            var monitor = new MutableOptionsMonitor<CheckoutOptions>(options);
            var hashService = new HashCpfService(monitor);
            var blockService = new PurchaseBlockService(harness.Db, monitor, harness.Scheduler, harness.AuditTrail, timeProvider: clock);
            var releaseHandler = new BlockedPurchaseReleaseHandler(harness.Db, harness.AuditTrail, timeProvider: clock);
            var refundService = new RefundRecordService(harness.Db, monitor, harness.AuditTrail);
            var alertService = new RefundSeriesAlertService(harness.Db, monitor, harness.AuditTrail);

            var job = new ProcessCheckoutEventJob(
                harness.Db,
                harness.AdapterSelector,
                harness.AuditTrail,
                harness.ProvisioningService,
                harness.TransitionService,
                harness.Scheduler,
                Microsoft.Extensions.Options.Options.Create(options),
                harness.ProcessJobLogger,
                hashService,
                blockService,
                releaseHandler,
                refundService,
                alertService);

            var orderId = $"ord-p17-{Guid.NewGuid():N}";
            var cpf = "111.222.333-44";
            var hashCpf = hashService.Compute(cpf).HashCpf!;
            var eventTypeWire = testCase.IsChargeback ? "chargeback" : "order_refunded";

            if (testCase.Scenario == RoutingScenario.PendingBlockedPurchase)
            {
                harness.Db.BlockedPurchases.Add(new BlockedPurchase
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = orderId,
                    HashCpf = hashCpf,
                    MatchedRefundRecordId = Guid.NewGuid(),
                    BlockedAtUtc = now.AddMinutes(-10),
                    UpdatedAtUtc = now.AddMinutes(-10)
                });
                harness.Db.SaveChanges();

                var raw = BuildRefundPayload(orderId, eventTypeWire, $"b-{orderId}@clinica.edu.br", cpf);
                var audit1 = harness.AuditTrail.RecordReceptionAsync("Kiwify", orderId, eventTypeWire, "198.51.100.1", CheckoutAuditEvent.ResultAceito, raw, receivedAtUtc: now).GetAwaiter().GetResult();
                job.ExecuteAsync(audit1.Id, $"job-1-{orderId}").GetAwaiter().GetResult();

                // Reexecução/reentrega idempotente
                var blockedFirst = harness.Db.BlockedPurchases.AsNoTracking().Single(b => b.ExternalOrderId == orderId);
                clock.Advance(TimeSpan.FromMinutes(5));
                releaseHandler.TryHandleBlockedPurchaseRefundAsync(harness.Adapter.Parse(raw), audit1.Id).GetAwaiter().GetResult();
                var blockedSecond = harness.Db.BlockedPurchases.AsNoTracking().Single(b => b.ExternalOrderId == orderId);

                var noRefundRecords = !harness.Db.RefundRecords.AsNoTracking().Any();
                var noAlerts = !harness.Db.RefundSeriesAlerts.AsNoTracking().Any();
                var noSuspensionEmail = !harness.Scheduler.EnqueuedEmails.Any(e => e.EmailType == CheckoutEmailType.Suspension);
                var diagLogged = harness.Db.Logs.AsNoTracking().Any(l => l.EntityType == BlockedPurchaseReleaseHandler.CategoryBlockedPurchaseRefunded);

                return (blockedFirst.RefundedAtUtc.HasValue
                    && blockedFirst.ReleasedOrRefundedBy == BlockedPurchaseReleaseHandler.SystemWebhookActor
                    && blockedSecond.RefundedAtUtc == blockedFirst.RefundedAtUtc
                    && blockedSecond.ReleasedOrRefundedBy == blockedFirst.ReleasedOrRefundedBy
                    && noRefundRecords && noAlerts && noSuspensionEmail && diagLogged)
                    .ToProperty().Label("PendingBlockedPurchase");
            }

            if (testCase.Scenario == RoutingScenario.OrphanNoTenant)
            {
                var raw = BuildRefundPayload(orderId, eventTypeWire, $"orphan-{orderId}@clinica.edu.br", cpf);
                var audit1 = harness.AuditTrail.RecordReceptionAsync("Kiwify", orderId, eventTypeWire, "198.51.100.1", CheckoutAuditEvent.ResultAceito, raw, receivedAtUtc: now).GetAwaiter().GetResult();
                job.ExecuteAsync(audit1.Id, $"job-1-{orderId}").GetAwaiter().GetResult();

                // Reentrega idempotente
                job.ExecuteAsync(audit1.Id, $"job-2-{orderId}").GetAwaiter().GetResult();

                var noRefundRecords = !harness.Db.RefundRecords.AsNoTracking().Any();
                var noEmails = harness.Scheduler.EnqueuedEmails.Count == 0;
                var orphanLogs = harness.Db.Logs.AsNoTracking()
                    .Where(l => l.EntityType == BlockedPurchaseReleaseHandler.CategoryOrphanRefund
                             && l.Message.Contains(BlockedPurchaseReleaseHandler.OrphanMessagePrefix))
                    .ToList();

                // Ordem invertida (Req 11.10 / 11.15): se a BlockedPurchase chegar depois, já nasce marcada como devolvida!
                harness.Db.RefundRecords.Add(new RefundRecord
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = $"prior-ref-{orderId}",
                    TenantId = "t-prior",
                    HashCpf = hashCpf,
                    Origin = RefundOrigin.Reembolso,
                    OccurredAtUtc = now.AddDays(-10)
                });
                harness.Db.SaveChanges();

                var decision = blockService.EvaluateAsync(new CheckoutEvent
                {
                    Gateway = "Kiwify",
                    ExternalOrderId = orderId,
                    EventType = CheckoutEventType.OrderApproved,
                    BuyerEmail = $"orphan-{orderId}@clinica.edu.br",
                    BuyerCpfRaw = cpf,
                    ReceivedAtUtc = now.AddMinutes(1)
                }, hashCpf).GetAwaiter().GetResult();

                var createdBlocked = harness.Db.BlockedPurchases.AsNoTracking().Single(b => b.ExternalOrderId == orderId);

                return (noRefundRecords && noEmails && orphanLogs.Count == 1
                    && decision.IsBlocked && decision.AlreadyRefunded
                    && createdBlocked.RefundedAtUtc.HasValue
                    && createdBlocked.ReleasedOrRefundedBy == BlockedPurchaseReleaseHandler.SystemWebhookActor)
                    .ToProperty().Label("OrphanNoTenant + ReverseOrder");
            }

            // Desfecho 3: Tenant associado -> RefundRecord + suspensão na mesma transação
            {
                var approvedRaw = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    order_id = orderId,
                    webhook_event_type = "order_approved",
                    Customer = new { email = $"tenant-{orderId}@clinica.edu.br", full_name = "Profissional", CPF = cpf },
                    Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
                }));
                var auditApp = harness.AuditTrail.RecordReceptionAsync("Kiwify", orderId, "order_approved", "198.51.100.1", CheckoutAuditEvent.ResultAceito, approvedRaw, receivedAtUtc: now.AddHours(-1)).GetAwaiter().GetResult();
                job.ExecuteAsync(auditApp.Id, $"job-app-{orderId}").GetAwaiter().GetResult();

                var refundRaw = BuildRefundPayload(orderId, eventTypeWire, $"tenant-{orderId}@clinica.edu.br", cpf);
                var auditRef = harness.AuditTrail.RecordReceptionAsync("Kiwify", orderId, eventTypeWire, "198.51.100.1", CheckoutAuditEvent.ResultAceito, refundRaw, receivedAtUtc: now).GetAwaiter().GetResult();
                job.ExecuteAsync(auditRef.Id, $"job-ref-{orderId}").GetAwaiter().GetResult();
                // Repetição idempotente
                job.ExecuteAsync(auditRef.Id, $"job-ref-dup-{orderId}").GetAwaiter().GetResult();

                var refundRows = harness.Db.RefundRecords.AsNoTracking().Where(r => r.ExternalOrderId == orderId).ToList();
                var sub = harness.Db.PlanSubscriptions.AsNoTracking().Single();
                var expectedOrigin = testCase.IsChargeback ? RefundOrigin.Chargeback : RefundOrigin.Reembolso;
                var suspEmails = harness.Scheduler.EnqueuedEmails.Where(e => e.EmailType == CheckoutEmailType.Suspension).ToList();

                return (refundRows.Count == 1
                    && refundRows[0].Origin == expectedOrigin
                    && refundRows[0].TenantId == sub.TenantId
                    && refundRows[0].HashCpf == hashCpf
                    && sub.Status == SubscriptionStatus.Suspended
                    && suspEmails.Count == 1)
                    .ToProperty().Label($"TenantAssociated: rows={refundRows.Count}, status={sub.Status}, suspEmails={suspEmails.Count}");
            }
        }

        private static byte[] BuildRefundPayload(string orderId, string eventType, string email, string cpf) =>
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                order_id = orderId,
                webhook_event_type = eventType,
                Customer = new { email, full_name = "Cliente Teste", CPF = cpf },
                Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
            }));

        public enum RoutingScenario { PendingBlockedPurchase, OrphanNoTenant, TenantAssociated }
        public sealed record RoutingCase(RoutingScenario Scenario, bool IsChargeback);

        public static class RoutingCaseArb
        {
            public static Arbitrary<RoutingCase> Arbitrary()
            {
                var gen = from s in Gen.Elements(
                              RoutingScenario.PendingBlockedPurchase,
                              RoutingScenario.OrphanNoTenant,
                              RoutingScenario.TenantAssociated)
                          from cb in Arb.Generate<bool>()
                          select new RoutingCase(s, cb);
                return gen.ToArbitrary();
            }
        }
    }
}
