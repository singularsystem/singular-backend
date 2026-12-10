using System;
using System.Linq;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Services.Antifraud;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class SupportAlertEmailPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 32: Aviso_Suporte é enviado no máximo uma vez por Compra_Bloqueada e nunca contém dados do comprador
        // Validates: Requirements 14.1, 14.3, 14.4, 14.6, 14.8, 14.9
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(AlertEmailCaseArb) })]
        public Property Support_alert_is_sent_at_most_once_respects_refunded_state_and_never_exposes_buyer_pii(AlertEmailCase testCase)
        {
            var id = Interlocked.Increment(ref _seq);
            var now = new DateTime(2026, 12, 10, 15, 30, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
            var options = new CheckoutOptions
            {
                HashCpfSecret = "segredo-p32-teste",
                SupportEmail = "singularsystemm@gmail.com",
                SupportAlertRetry = new CheckoutSupportAlertRetryOptions { Attempts = 5 }
            };

            var monitor = new MutableOptionsMonitor<CheckoutOptions>(options);
            var hashService = new HashCpfService(monitor);
            var cpfDigits = $"{(20000000000L + id):D11}";
            var formattedCpf = $"{cpfDigits[..3]}.{cpfDigits[3..6]}.{cpfDigits[6..9]}-{cpfDigits[9..]}";
            var hashCpf = hashService.Compute(cpfDigits).HashCpf!;
            var buyerName = $"Comprador Pii {id} Silva";
            var buyerEmail = $"comprador.pii.{id}@escola-privada.edu.br";
            var orderId = $"ord-p32-{id}";

            _harness.Db.BlockedPurchases.Add(new BlockedPurchase
            {
                Id = Guid.NewGuid(),
                ExternalOrderId = orderId,
                HashCpf = hashCpf,
                MatchedRefundRecordId = Guid.NewGuid(),
                BlockedAtUtc = now,
                RefundedAtUtc = testCase.AlreadyRefunded ? now.AddMinutes(-1) : null,
                ReleasedOrRefundedBy = testCase.AlreadyRefunded ? "sistema/webhook" : null,
                SupportAlertSent = false,
                UpdatedAtUtc = now
            });
            _harness.Db.SaveChanges();

            var fakeEmail = new FakeEmailService
            {
                AlwaysFail = testCase.AlwaysFailSmtp
            };
            var templateSvc = new CheckoutEmailService(options);
            var emailJob = new SendTransactionalEmailJob(
                fakeEmail,
                templateSvc,
                _harness.AuditTrail,
                _harness.Db,
                Microsoft.Extensions.Options.Options.Create(options),
                _harness.EmailJobLogger,
                clock)
            {
                SkipRealDelayForTesting = true
            };

            var req = new CheckoutEmailDispatchRequest(
                Gateway: "Kiwify",
                ExternalOrderId: orderId,
                EmailType: CheckoutEmailType.BlockedPurchaseSupportAlert,
                RecipientEmail: options.SupportEmail,
                RecipientName: buyerName, // mesmo se alguém passasse nome, o template nunca pode incluir!
                ActivatedAtUtc: now);

            // Executa 2 vezes (simulando reprocessamento / reexecução)
            emailJob.ExecuteAsync(req).GetAwaiter().GetResult();
            emailJob.ExecuteAsync(req).GetAwaiter().GetResult();

            var blockedAfter = _harness.Db.BlockedPurchases.AsNoTracking().Single(b => b.ExternalOrderId == orderId);

            if (testCase.AlreadyRefunded)
            {
                return (fakeEmail.SentEmails.Count == 0 && !blockedAfter.SupportAlertSent)
                    .ToProperty()
                    .Label($"AlreadyRefunded: sent={fakeEmail.SentEmails.Count}, flag={blockedAfter.SupportAlertSent}");
            }

            if (testCase.AlwaysFailSmtp)
            {
                // 5 retries (+ 1 tentativa inicial) por execução; BlockedPurchase continua consultável e SupportAlertSent = false
                var terminalLogged = _harness.Db.Logs.AsNoTracking()
                    .Any(l => l.EntityType == CheckoutAuditTrailService.CategoryEmailTerminalFailure
                           && l.Message.Contains(orderId));
                return (fakeEmail.SentEmails.Count == 0 && !blockedAfter.SupportAlertSent && terminalLogged)
                    .ToProperty()
                    .Label($"AlwaysFail: sent={fakeEmail.SentEmails.Count}, flag={blockedAfter.SupportAlertSent}, diag={terminalLogged}");
            }

            // Sucesso: enviado EXATAMENTE 1 vez, flag marcada, conteúdo válido e ZERO PII do comprador!
            if (fakeEmail.SentEmails.Count != 1 || !blockedAfter.SupportAlertSent)
            {
                return false.ToProperty().Label($"Success count mismatch: sent={fakeEmail.SentEmails.Count}, flag={blockedAfter.SupportAlertSent}");
            }

            var sent = fakeEmail.SentEmails[0];
            var combined = $"{sent.Subject}\n{sent.Body}";

            var hasOrderId = combined.Contains(orderId, StringComparison.Ordinal);
            var hasUtcDate = combined.Contains("2026-12-10T15:30:00Z", StringComparison.Ordinal);
            var hasKiwifyInstruction = combined.Contains("Kiwify", StringComparison.OrdinalIgnoreCase)
                && combined.Contains("reembols", StringComparison.OrdinalIgnoreCase);

            var leaksCpf = combined.Contains(cpfDigits, StringComparison.Ordinal)
                || combined.Contains(formattedCpf, StringComparison.Ordinal);
            var leaksBuyer = combined.Contains(buyerName, StringComparison.OrdinalIgnoreCase)
                || combined.Contains(buyerEmail, StringComparison.OrdinalIgnoreCase);

            // Nenhum trecho de 8 ou mais caracteres do Hash_CPF pode aparecer!
            var leaksHashChunk = false;
            for (var start = 0; start <= hashCpf.Length - 8; start += 4)
            {
                var chunk = hashCpf.Substring(start, 8);
                if (combined.Contains(chunk, StringComparison.OrdinalIgnoreCase))
                {
                    leaksHashChunk = true;
                    break;
                }
            }

            return (sent.To == options.SupportEmail
                && hasOrderId && hasUtcDate && hasKiwifyInstruction
                && !leaksCpf && !leaksBuyer && !leaksHashChunk)
                .ToProperty()
                .Label($"hasOrder={hasOrderId}, hasUtc={hasUtcDate}, hasKiwify={hasKiwifyInstruction}, leaksCpf={leaksCpf}, leaksBuyer={leaksBuyer}, leaksHash={leaksHashChunk}");
        }

        public sealed record AlertEmailCase(bool AlreadyRefunded, bool AlwaysFailSmtp);

        public static class AlertEmailCaseArb
        {
            public static Arbitrary<AlertEmailCase> Arbitrary()
            {
                var gen = from refunded in Gen.Elements(false, false, true)
                          from fail in Gen.Elements(false, false, true)
                          select new AlertEmailCase(refunded, fail);
                return gen.ToArbitrary();
            }
        }
    }
}
