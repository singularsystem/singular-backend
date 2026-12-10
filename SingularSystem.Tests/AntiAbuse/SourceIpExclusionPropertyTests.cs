using System;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class SourceIpExclusionPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 14: SourceIp nunca aparece em identificação do comprador ou em Registro_Reembolso
        // Validates: Requirements 3.5
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(SourceIpCaseArb) })]
        public Property SourceIp_never_appears_in_buyer_identification_or_RefundRecord(SourceIpCase testCase)
        {
            var id = Interlocked.Increment(ref _seq);
            var orderId = $"ord-ip-{id}";
            var tenantId = $"tenant-ip-{id}";

            // Grava CheckoutAuditEvent com SourceIp arbitrário (IP do servidor da Kiwify)
            var rawPayload = System.Text.Encoding.UTF8.GetBytes(
                $"{{\"order_id\":\"{orderId}\",\"webhook_event_type\":\"order_refunded\",\"Customer\":{{\"email\":\"cliente@clinica.com.br\",\"CPF\":\"123.456.789-09\",\"ip\":\"{testCase.SourceIp}\"}}}}");

            _harness.AuditTrail.RecordReceptionAsync(
                gateway: "Kiwify",
                externalOrderId: orderId,
                eventType: "order_refunded",
                sourceIp: testCase.SourceIp,
                result: CheckoutAuditEvent.ResultAceito,
                rawPayload: rawPayload).GetAwaiter().GetResult();

            var parsed = _harness.Adapter.Parse(rawPayload);
            var optionsMonitor = new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions { HashCpfSecret = "secret-ip-test" });
            var hashSvc = new HashCpfService(optionsMonitor);
            var recordSvc = new RefundRecordService(_harness.Db, optionsMonitor, _harness.AuditTrail);

            var hash = hashSvc.Compute(parsed.BuyerCpfRaw, orderId).HashCpf;
            var domain = BuyerIdentityNormalizer.ExtractEmailDomain(parsed.BuyerEmail);
            var record = recordSvc.RecordAsync(parsed, tenantId, hash, domain, RefundOrigin.Reembolso)
                .GetAwaiter().GetResult()!;

            var serializedRecord = System.Text.Json.JsonSerializer.Serialize(record);
            var containsSourceIp = serializedRecord.Contains(testCase.SourceIp, StringComparison.OrdinalIgnoreCase);

            // Também confirma que a entidade RefundRecord não tem nenhuma propriedade IP
            var hasIpProperty = typeof(RefundRecord).GetProperties()
                .Any(p => p.Name.Contains("Ip", StringComparison.OrdinalIgnoreCase));

            return (!containsSourceIp && !hasIpProperty).ToProperty()
                .Label($"sourceIp='{testCase.SourceIp}' não pode aparecer em RefundRecord.");
        }

        public sealed record SourceIpCase(string SourceIp);

        public static class SourceIpCaseArb
        {
            public static Arbitrary<SourceIpCase> Arbitrary()
            {
                var gen = from a in Gen.Choose(1, 254)
                          from b in Gen.Choose(0, 255)
                          from c in Gen.Choose(0, 255)
                          from d in Gen.Choose(1, 254)
                          select new SourceIpCase($"{a}.{b}.{c}.{d}");
                return gen.ToArbitrary();
            }
        }
    }
}
