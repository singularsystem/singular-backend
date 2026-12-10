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
    public sealed class TrialQuotaOutsideWindowPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 3: Fora do Período_Inicial ou sem Assinatura, a cota nunca recusa
        // Validates: Requirements 1.6, 1.10
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(OutsideWindowCaseArb) })]
        public Property Outside_window_or_without_subscription_always_returns_NotApplicable_without_touching_state(
            OutsideWindowCase testCase)
        {
            var id = Interlocked.Increment(ref _seq);
            var tenantId = $"tenant-p3-{id}";
            var firstActivated = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            var now = firstActivated.AddHours(168).AddSeconds(testCase.ExtraSecondsAfter168h);

            if (testCase.HasSubscription)
            {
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
            }

            // Pré-popula contador acima do limite para provar que não é consultado nem alterado
            _harness.Db.TrialQuotaCounters.Add(new TrialQuotaCounter
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                OperationType = testCase.OpType,
                Count = testCase.StoredCounterValue,
                UpdatedAt = firstActivated
            });
            _harness.Db.SaveChanges();

            var svc = new TrialQuotaService(
                _harness.Db,
                new TrialWindowService(_harness.Db),
                new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions()),
                timeProvider: new MutableTimeProvider(new DateTimeOffset(now, TimeSpan.Zero)));

            var key = testCase.OpType == TrialOperationType.Pdf
                ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid())
                : null;

            var res = svc.ReserveAsync(tenantId, testCase.OpType, key).GetAwaiter().GetResult();

            var counterAfter = _harness.Db.TrialQuotaCounters.AsNoTracking()
                .Single(c => c.TenantId == tenantId && c.OperationType == testCase.OpType).Count;
            var reservationsCreated = _harness.Db.TrialQuotaReservations.AsNoTracking()
                .Count(r => r.TenantId == tenantId);

            return (res.Outcome == TrialReservationOutcome.NotApplicable
                && res.Allowed
                && res.ReservationId is null
                && counterAfter == testCase.StoredCounterValue
                && reservationsCreated == 0).ToProperty()
                .Label($"outcome={res.Outcome}, counterAfter={counterAfter}, reservations={reservationsCreated}");
        }

        public sealed record OutsideWindowCase(
            bool HasSubscription,
            TrialOperationType OpType,
            int ExtraSecondsAfter168h,
            int StoredCounterValue);

        public static class OutsideWindowCaseArb
        {
            public static Arbitrary<OutsideWindowCase> Arbitrary()
            {
                var gen = from hasSub in Arb.Default.Bool().Generator
                          from op in Gen.Elements(TrialOperationType.Ia, TrialOperationType.Pdf)
                          from extra in Gen.Choose(0, 30 * 24 * 3600)
                          from stored in Gen.Choose(0, 20)
                          select new OutsideWindowCase(hasSub, op, extra, stored);
                return gen.ToArbitrary();
            }
        }
    }
}
