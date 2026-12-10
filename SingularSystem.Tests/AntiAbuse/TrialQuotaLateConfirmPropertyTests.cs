using System;
using System.Linq;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Models.Entities;
using SingularSystem.Services.TrialQuota;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class TrialQuotaLateConfirmPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 35: Confirmação tardia nunca excede o limite
        // Validates: Requirements 1.23
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(LateConfirmCaseArb) })]
        public Property Late_confirm_consumes_only_if_under_limit_and_never_exceeds_limit(LateConfirmCase testCase)
        {
            var id = Interlocked.Increment(ref _seq);
            var tenantId = $"tenant-p35-{id}";
            var firstActivated = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(firstActivated.AddHours(6), TimeSpan.Zero));
            var options = new CheckoutOptions { Quota = new CheckoutQuotaOptions { ReservationTtlMinutes = 5 } };

            _harness.Db.PlanSubscriptions.Add(new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = tenantId,
                PlanType = PlanType.Standard,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 5,
                MaxUsers = 0,
                StartDate = firstActivated,
                FirstActivatedAt = firstActivated,
                CreatedAt = firstActivated
            });
            _harness.Db.SaveChanges();

            var svc = new TrialQuotaService(
                _harness.Db,
                new TrialWindowService(_harness.Db),
                new MutableOptionsMonitor<CheckoutOptions>(options),
                auditTrail: _harness.AuditTrail,
                timeProvider: clock);

            var limit = TrialQuotaLimits.For(testCase.OpType);

            // 1. Cria a reserva que vai expirar
            var lateKey = testCase.OpType == TrialOperationType.Pdf ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid()) : null;
            var lateRes = svc.ReserveAsync(tenantId, testCase.OpType, lateKey).GetAwaiter().GetResult();

            // 2. Avança o relógio além do TTL (reserva expira)
            clock.Advance(TimeSpan.FromMinutes(6));

            // 3. Outras operações preenchem ConfirmedAfterExpire confirmadas + ActiveAfterExpire reservas ativas
            for (var i = 0; i < testCase.ConfirmedAfterExpire; i++)
            {
                var k = testCase.OpType == TrialOperationType.Pdf ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid()) : null;
                var r = svc.ReserveAsync(tenantId, testCase.OpType, k).GetAwaiter().GetResult();
                svc.ConfirmAsync(r.ReservationId!.Value).GetAwaiter().GetResult();
            }

            for (var i = 0; i < testCase.ActiveAfterExpire; i++)
            {
                var k = testCase.OpType == TrialOperationType.Pdf ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid()) : null;
                svc.ReserveAsync(tenantId, testCase.OpType, k).GetAwaiter().GetResult();
            }

            // 4. Confirmação tardia da reserva expirada
            var outcome = svc.ConfirmAsync(lateRes.ReservationId!.Value).GetAwaiter().GetResult();
            var finalCount = _harness.Db.TrialQuotaCounters.AsNoTracking()
                .Single(c => c.TenantId == tenantId && c.OperationType == testCase.OpType).Count;

            var hadCapacity = testCase.ConfirmedAfterExpire + testCase.ActiveAfterExpire < limit;
            if (hadCapacity)
            {
                return (outcome == TrialConfirmOutcome.ConfirmedLate
                    && finalCount == testCase.ConfirmedAfterExpire + 1
                    && finalCount <= limit).ToProperty()
                    .Label($"hadCapacity=true: outcome={outcome}, finalCount={finalCount}, limit={limit}");
            }

            return (outcome == TrialConfirmOutcome.NotConsumedLateOverLimit
                && finalCount == testCase.ConfirmedAfterExpire
                && finalCount <= limit).ToProperty()
                .Label($"hadCapacity=false: outcome={outcome}, finalCount={finalCount}, limit={limit}");
        }

        public sealed record LateConfirmCase(
            TrialOperationType OpType,
            int ConfirmedAfterExpire,
            int ActiveAfterExpire);

        public static class LateConfirmCaseArb
        {
            public static Arbitrary<LateConfirmCase> Arbitrary()
            {
                var gen = from op in Gen.Elements(TrialOperationType.Ia, TrialOperationType.Pdf)
                          let limit = TrialQuotaLimits.For(op)
                          from conf in Gen.Choose(0, limit)
                          from act in Gen.Choose(0, limit - conf)
                          select new LateConfirmCase(op, conf, act);
                return gen.ToArbitrary();
            }
        }
    }
}
