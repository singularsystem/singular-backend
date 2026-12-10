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
    public sealed class MissingFieldDiagnosticPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 21: Diagnóstico de campo ausente nunca expõe outros dados pessoais do evento
        // Validates: Requirements 7.1
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(MissingFieldCaseArb) })]
        public Property Missing_field_diagnostic_contains_field_and_event_id_without_leaking_other_pii(
            MissingFieldCase testCase)
        {
            var id = Interlocked.Increment(ref _seq);
            var orderId = $"ord-miss-{id}";

            var optionsMonitor = new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions { HashCpfSecret = "secret-diag-test" });
            var hashSvc = new HashCpfService(optionsMonitor);
            var recordSvc = new RefundRecordService(_harness.Db, optionsMonitor, _harness.AuditTrail);

            var rawCpf = testCase.CpfMissing ? null : testCase.PresentCpf;
            var rawEmail = testCase.EmailMissing ? null : testCase.PresentEmail;

            var ev = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = orderId,
                EventType = CheckoutEventType.OrderRefunded,
                BuyerEmail = rawEmail ?? string.Empty,
                BuyerName = testCase.BuyerName,
                BuyerCpfRaw = rawCpf,
                ReceivedAtUtc = DateTime.UtcNow
            };

            var hash = hashSvc.Compute(rawCpf, orderId).HashCpf;
            var domain = BuyerIdentityNormalizer.ExtractEmailDomain(rawEmail);

            recordSvc.RecordAsync(ev, $"tenant-miss-{id}", hash, domain, RefundOrigin.Reembolso)
                .GetAwaiter().GetResult();

            var diags = _harness.Db.Logs.AsNoTracking()
                .Where(l => l.EntityType == RefundRecordService.CategoryAntifraudDiagnostic && l.Message.Contains(orderId))
                .ToList();

            if (diags.Count == 0)
            {
                return false.ToProperty().Label("Esperava ao menos 1 diagnóstico de campo ausente.");
            }

            var hasExpectedFieldName = (!testCase.CpfMissing || diags.Any(d => d.Message.Contains("Customer.CPF")))
                && (!testCase.EmailMissing || diags.Any(d => d.Message.Contains("Customer.email")));

            var allDiagText = string.Join(" | ", diags.Select(d => $"{d.Message} {d.Details}"));
            var leaksName = allDiagText.Contains(testCase.BuyerName, StringComparison.OrdinalIgnoreCase);
            var leaksCpf = allDiagText.Contains(testCase.PresentCpf, StringComparison.OrdinalIgnoreCase);
            var leaksEmail = allDiagText.Contains(testCase.PresentEmail, StringComparison.OrdinalIgnoreCase);

            return (hasExpectedFieldName && !leaksName && !leaksCpf && !leaksEmail).ToProperty()
                .Label($"hasField={hasExpectedFieldName}, leaksName={leaksName}, leaksCpf={leaksCpf}, leaksEmail={leaksEmail}");
        }

        public sealed record MissingFieldCase(
            bool CpfMissing,
            bool EmailMissing,
            string BuyerName,
            string PresentCpf,
            string PresentEmail);

        public static class MissingFieldCaseArb
        {
            private static readonly char[] Digits = "0123456789".ToCharArray();

            public static Arbitrary<MissingFieldCase> Arbitrary()
            {
                var modeGen = Gen.Elements((true, false), (false, true), (true, true));
                var nameGen = Gen.Elements("Mariana Ferreira Silva", "Carlos Eduardo Mendes", "Fernanda Oliveira Costa");
                var cpfGen = from arr in Gen.ArrayOf(11, Gen.Elements(Digits))
                             select new string(arr);
                var emailGen = Gen.Elements("mariana.privada@clinica-sp.com.br", "carlos.pessoal@escola-rj.edu.br");

                var gen = from m in modeGen
                          from name in nameGen
                          from cpf in cpfGen
                          from email in emailGen
                          select new MissingFieldCase(m.Item1, m.Item2, name, cpf, email);

                return gen.ToArbitrary();
            }
        }
    }
}
