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
    public sealed class RefundSeriesAlertFailurePropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 20: Falha na avaliação do alerta não afeta o resultado do reembolso
        // Validates: Requirements 5.8, 5.9
        [Property(MaxTest = 100)]
        public Property Alert_evaluation_failure_never_reverts_refund_record_and_logs_diagnostic(NonEmptyString exceptionReason)
        {
            var id = Interlocked.Increment(ref _seq);
            var orderId = $"ord-p20-{id}";
            var tenantId = $"tenant-p20-{id}";
            var hashCpf = $"{id:x64}"[..64];

            var refundService = new RefundRecordService(
                _harness.Db,
                new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions()),
                auditTrail: _harness.AuditTrail);

            var alertService = new RefundSeriesAlertService(
                _harness.Db,
                new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions()),
                auditTrail: _harness.AuditTrail)
            {
                OnBeforeEvaluateForTesting = _ => throw new InvalidOperationException($"Falha simulada: {exceptionReason.Get}")
            };

            var ev = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = orderId,
                EventType = CheckoutEventType.OrderRefunded,
                BuyerEmail = $"cliente-{id}@clinica-{id}.com.br",
                ReceivedAtUtc = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc)
            };

            var record = refundService.RecordAsync(ev, tenantId, hashCpf, $"clinica-{id}.com.br", RefundOrigin.Reembolso)
                .GetAwaiter().GetResult();

            if (record is null)
            {
                return false.ToProperty().Label("RefundRecord deveria ter sido gravado.");
            }

            // EvaluateAsync NÃO pode propagar exceção (Req 5.8)
            Exception? escaped = null;
            try
            {
                alertService.EvaluateAsync(record).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                escaped = ex;
            }

            var recordStillPersisted = _harness.Db.RefundRecords.AsNoTracking()
                .Any(r => r.ExternalOrderId == orderId);

            var diagLogged = _harness.Db.Logs.AsNoTracking()
                .Any(l => l.EntityType == RefundSeriesAlertService.CategoryAlertEvaluationFailure
                       && l.Message.Contains(orderId));

            return (escaped is null && recordStillPersisted && diagLogged)
                .ToProperty()
                .Label($"escaped={escaped?.GetType().Name}, persisted={recordStillPersisted}, diagLogged={diagLogged}");
        }
    }
}
