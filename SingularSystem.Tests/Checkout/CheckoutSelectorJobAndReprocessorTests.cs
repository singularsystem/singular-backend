using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 5.7: Testes de <see cref="Jobs.ProcessCheckoutEventJob"/> e <see cref="BlockedPurchaseReprocessor"/>
    /// com <see cref="Integrations.Checkout.ICheckoutGatewayAdapterSelector"/>:
    /// gateway desconhecido registra <c>unknown_gateway</c> sem efeito, e eventos Kiwify antigos continuam funcionando (regressão).
    /// Validates: Requirements 5.6, 11.3
    /// </summary>
    public sealed class CheckoutSelectorJobAndReprocessorTests
    {
        [Fact]
        public async Task ProcessJob_with_unknown_gateway_records_unknown_gateway_diagnostic_without_throwing_or_side_effects()
        {
            using var harness = new CheckoutTestHarness();

            var payload = Encoding.UTF8.GetBytes("{\"order_id\":\"unk-1\"}");
            var audit = await harness.AuditTrail.RecordReceptionAsync(
                gateway: "GatewayInexistente",
                externalOrderId: "unk-1",
                eventType: "order_approved",
                sourceIp: null,
                result: CheckoutAuditEvent.ResultAceito,
                rawPayload: payload);

            await harness.ProcessJob.ExecuteAsync(audit.Id, "job-unknown-gw");

            Assert.Empty(harness.Db.Users);
            Assert.Empty(harness.Db.PlanSubscriptions);
            Assert.Empty(harness.Db.ProcessedCheckoutEvents);
            Assert.Empty(harness.Scheduler.EnqueuedEmails);

            var diag = Assert.Single(harness.Db.Logs, l =>
                l.Details != null && l.Details.Contains("unknown_gateway", StringComparison.Ordinal));
            Assert.Contains("GatewayInexistente", diag.Message);
        }

        [Fact]
        public async Task BlockedPurchaseReprocessor_with_unknown_gateway_records_unknown_gateway_without_side_effects()
        {
            using var harness = new CheckoutTestHarness();

            var payload = Encoding.UTF8.GetBytes("{\"order_id\":\"blk-unk-1\"}");
            var audit = await harness.AuditTrail.RecordReceptionAsync(
                gateway: "GatewayInexistente",
                externalOrderId: "blk-unk-1",
                eventType: "order_approved",
                sourceIp: null,
                result: CheckoutAuditEvent.ResultAceito,
                rawPayload: payload);

            var blocked = new BlockedPurchase
            {
                Id = Guid.NewGuid(),
                ExternalOrderId = "blk-unk-1",
                HashCpf = "hash-fake-0001",
                MatchedRefundRecordId = Guid.NewGuid(),
                BlockedAtUtc = DateTime.UtcNow,
                CheckoutAuditEventId = audit.Id,
                UpdatedAtUtc = DateTime.UtcNow
            };
            harness.Db.BlockedPurchases.Add(blocked);
            await harness.Db.SaveChangesAsync();

            var reprocessor = new BlockedPurchaseReprocessor(
                harness.Db,
                harness.AuditTrail,
                harness.AdapterSelector,
                harness.ProvisioningService);

            var result = await reprocessor.ReprocessAsync(blocked.Id, "admin-1");

            Assert.Equal(ReprocessOutcome.Failed, result.Outcome);
            Assert.Equal("unknown_gateway", result.ErrorDiagnostic);
            Assert.Empty(harness.Db.Users);
            Assert.Empty(harness.Db.PlanSubscriptions);
            Assert.Contains(harness.Db.Logs, l =>
                l.Details != null && l.Details.Contains("unknown_gateway", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Reprocessing_stored_Kiwify_event_produces_identical_provisioning_result_as_before()
        {
            using var harness = new CheckoutTestHarness();

            var kiwifyPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                order_id = "kiw-legacy-100",
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email = "legacy.kiwify@example.com", full_name = "Cliente Kiwify Legado" },
                product_id = "kiwify-plan-standard"
            }));

            var audit = await harness.AuditTrail.RecordReceptionAsync(
                gateway: "Kiwify",
                externalOrderId: "kiw-legacy-100",
                eventType: "order_approved",
                sourceIp: null,
                result: CheckoutAuditEvent.ResultAceito,
                rawPayload: kiwifyPayload);

            await harness.ProcessJob.ExecuteAsync(audit.Id, "job-kiw-legacy-100");

            var user = Assert.Single(harness.Db.Users, u => u.Email == "legacy.kiwify@example.com");
            var sub = Assert.Single(harness.Db.PlanSubscriptions, s => s.TenantId == user.Id);
            Assert.Equal(PlanType.Standard, sub.PlanType);
            Assert.Equal(SubscriptionStatus.Active, sub.Status);
            Assert.Equal("kiw-legacy-100", sub.ExternalPaymentId);

            var welcome = Assert.Single(harness.Scheduler.EnqueuedEmails);
            Assert.Equal("Kiwify", welcome.Gateway);
        }
    }
}
