using System;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Services.TrialQuota;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class TrialWindowLateBackfillPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private readonly TrialWindowService _service;
        private int _seq;

        public TrialWindowLateBackfillPropertyTests()
        {
            _service = new TrialWindowService(_harness.Db);
        }

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 7: Preenchimento tardio de Data_Primeira_Ativação no momento da checagem
        // Validates: Requirements 1.16
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(StartDateArb) })]
        public Property Late_backfill_populates_FirstActivatedAt_from_current_StartDate_once_and_preserves_it(DateTime startDateUtc)
        {
            var id = Interlocked.Increment(ref _seq);
            var tenantId = $"tenant-late-{id}";
            var subId = Guid.NewGuid();

            _harness.Db.PlanSubscriptions.Add(new PlanSubscription
            {
                ID = subId,
                TenantId = tenantId,
                PlanType = PlanType.Standard,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 5,
                MaxUsers = 0,
                StartDate = startDateUtc,
                FirstActivatedAt = null,
                CreatedAt = startDateUtc
            });
            _harness.Db.SaveChanges();

            // 1ª checagem: preenche com StartDate
            var firstCheck = _service.GetOrBackfillFirstActivatedAtAsync(tenantId).GetAwaiter().GetResult();

            // Modifica StartDate posteriormente (como em upgrade/renovação)
            var tracked = _harness.Db.PlanSubscriptions.Find(subId)!;
            tracked.StartDate = startDateUtc.AddDays(30);
            _harness.Db.SaveChanges();

            // 2ª checagem: não altera FirstActivatedAt já preenchido
            var secondCheck = _service.GetOrBackfillFirstActivatedAtAsync(tenantId).GetAwaiter().GetResult();
            var persisted = _harness.Db.PlanSubscriptions.AsNoTracking().Single(s => s.ID == subId).FirstActivatedAt;

            var ok = firstCheck == startDateUtc && secondCheck == startDateUtc && persisted == startDateUtc;
            return ok.ToProperty()
                .Label($"expected={startDateUtc:O}, first={firstCheck:O}, second={secondCheck:O}, persisted={persisted:O}");
        }

        public static class StartDateArb
        {
            public static Arbitrary<DateTime> Arbitrary()
            {
                var baseDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var gen = from mins in Gen.Choose(0, 365 * 24 * 60)
                          select baseDate.AddMinutes(mins);
                return gen.ToArbitrary();
            }
        }
    }
}
