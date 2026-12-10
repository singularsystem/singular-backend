using System;
using System.Linq;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class RefundRecordMappingPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 18: Mapeamento de campos do Registro_Reembolso é correto e nunca inclui CPF em claro
        // Validates: Requirements 4.2, 4.4, 4.6, 4.9, 4.10
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(RefundMappingCaseArb) })]
        public Property RefundRecord_maps_fields_correctly_respects_chargeback_toggle_and_never_stores_raw_cpf(
            RefundMappingCase testCase)
        {
            var id = Interlocked.Increment(ref _seq);
            var orderId = $"ord-map-{id}";
            var tenantId = $"tenant-map-{id}";
            const string secret = "hmac-secret-test-garantia-7-dias";

            var options = new CheckoutOptions
            {
                HashCpfSecret = secret,
                Chargeback = new CheckoutChargebackOptions { CountsForBlock = testCase.ChargebackCountsForBlock }
            };
            var optionsMonitor = new MutableOptionsMonitor<CheckoutOptions>(options);
            var hashSvc = new HashCpfService(optionsMonitor);
            var recordSvc = new RefundRecordService(_harness.Db, optionsMonitor, _harness.AuditTrail);

            var hashResult = hashSvc.Compute(testCase.RawCpf, orderId);
            var emailDomain = BuyerIdentityNormalizer.ExtractEmailDomain(testCase.RawEmail);

            var ev = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = orderId,
                EventType = testCase.Origin == RefundOrigin.Chargeback ? CheckoutEventType.Chargeback : CheckoutEventType.OrderRefunded,
                BuyerEmail = testCase.RawEmail ?? string.Empty,
                BuyerCpfRaw = testCase.RawCpf,
                ReceivedAtUtc = testCase.OccurredAtUtc
            };

            var saved = recordSvc.RecordAsync(ev, tenantId, hashResult.HashCpf, emailDomain, testCase.Origin)
                .GetAwaiter().GetResult();

            if (testCase.Origin == RefundOrigin.Chargeback && !testCase.ChargebackCountsForBlock)
            {
                var notPersisted = !_harness.Db.RefundRecords.AsNoTracking().Any(r => r.ExternalOrderId == orderId);
                return (saved is null && notPersisted).ToProperty()
                    .Label("Com CountsForBlock=false, chargeback não deve gravar RefundRecord.");
            }

            if (saved is null)
            {
                return false.ToProperty().Label("RefundRecord deveria ter sido gravado.");
            }

            var reloaded = _harness.Db.RefundRecords.AsNoTracking().Single(r => r.ExternalOrderId == orderId);
            var validCpf = BuyerIdentityNormalizer.ExtractValidCpf(testCase.RawCpf);
            var expectedHash = validCpf is not null ? HashCpfService.ComputeHmacHex(validCpf, secret) : null;

            var fieldsOk = reloaded.ExternalOrderId == orderId
                && reloaded.TenantId == tenantId
                && reloaded.HashCpf == expectedHash
                && reloaded.EmailDomain == emailDomain
                && reloaded.Origin == testCase.Origin
                && reloaded.OccurredAtUtc == testCase.OccurredAtUtc;

            var noRawCpf = validCpf is null ||
                ((reloaded.HashCpf is null || !reloaded.HashCpf.Contains(validCpf)) &&
                 (reloaded.EmailDomain is null || !reloaded.EmailDomain.Contains(validCpf)) &&
                 !reloaded.ExternalOrderId.Contains(validCpf));

            // Idempotência: repetir com origem diferente preserva valores originais
            var otherOrigin = testCase.Origin == RefundOrigin.Reembolso ? RefundOrigin.Chargeback : RefundOrigin.Reembolso;
            var repeated = recordSvc.RecordAsync(ev, "other-tenant", "deadbeef", "other.com", otherOrigin)
                .GetAwaiter().GetResult();

            var idempotentOk = (otherOrigin == RefundOrigin.Chargeback && !testCase.ChargebackCountsForBlock)
                ? repeated is null
                : (repeated is not null && repeated.Id == reloaded.Id && repeated.Origin == testCase.Origin && repeated.HashCpf == reloaded.HashCpf);

            return (fieldsOk && noRawCpf && idempotentOk).ToProperty()
                .Label($"fieldsOk={fieldsOk}, noRawCpf={noRawCpf}, idempotentOk={idempotentOk}");
        }

        public sealed record RefundMappingCase(
            RefundOrigin Origin,
            bool ChargebackCountsForBlock,
            string? RawCpf,
            string? RawEmail,
            DateTime OccurredAtUtc);

        public static class RefundMappingCaseArb
        {
            private static readonly char[] Digits = "0123456789".ToCharArray();

            public static Arbitrary<RefundMappingCase> Arbitrary()
            {
                var cpfGen = Gen.OneOf(
                    Gen.Constant<string?>(null),
                    Gen.Constant<string?>(""),
                    Gen.Constant<string?>("12345"),
                    from arr in Gen.ArrayOf(11, Gen.Elements(Digits))
                    let d = new string(arr)
                    from masked in Arb.Default.Bool().Generator
                    select (string?)(masked ? $"{d[..3]}.{d.Substring(3, 3)}.{d.Substring(6, 3)}-{d.Substring(9, 2)}" : d));

                var emailGen = Gen.Elements<string?>(
                    null, "", "invalido", "ana@Escola.EDU.BR", "joao@gmail.com", "cli@Empresa.Com.Br");

                var baseDate = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
                var gen = from origin in Gen.Elements(RefundOrigin.Reembolso, RefundOrigin.Chargeback)
                          from cbFlag in Arb.Default.Bool().Generator
                          from cpf in cpfGen
                          from email in emailGen
                          from offset in Gen.Choose(0, 100000)
                          select new RefundMappingCase(origin, cbFlag, cpf, email, baseDate.AddMinutes(offset));

                return gen.ToArbitrary();
            }
        }
    }
}
