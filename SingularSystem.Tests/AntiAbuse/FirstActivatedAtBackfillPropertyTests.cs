using System;
using System.Collections.Generic;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Migrations;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class FirstActivatedAtBackfillPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 6: Backfill de Data_Primeira_Ativação usa a menor StartDate e é idempotente
        // Validates: Requirements 1.15
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(BackfillScenarioArb) })]
        public Property Backfill_sets_min_StartDate_for_null_rows_keeps_existing_and_is_idempotent(
            BackfillScenario scenario)
        {
            using var harness = new CheckoutTestHarness();
            var tenantA = "tenant-a-" + Guid.NewGuid().ToString("N");
            var tenantB = "tenant-b-" + Guid.NewGuid().ToString("N");

            // Tenant A: múltiplas assinaturas, todas com FirstActivatedAt nulo (deve receber MIN(StartDate))
            foreach (var dt in scenario.TenantAStartDates)
            {
                harness.Db.PlanSubscriptions.Add(new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = tenantA,
                    PlanType = PlanType.Standard,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = 5,
                    MaxUsers = 0,
                    StartDate = dt,
                    FirstActivatedAt = null,
                    CreatedAt = dt
                });
            }

            // Tenant B: já tem FirstActivatedAt preenchido em uma assinatura (não pode ser sobrescrito)
            var prefilledId = Guid.NewGuid();
            harness.Db.PlanSubscriptions.Add(new PlanSubscription
            {
                ID = prefilledId,
                TenantId = tenantB,
                PlanType = PlanType.Golden,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 0,
                MaxUsers = 0,
                StartDate = scenario.PreFilledOriginalFirstActivatedAt.AddDays(5),
                FirstActivatedAt = scenario.PreFilledOriginalFirstActivatedAt,
                CreatedAt = scenario.PreFilledOriginalFirstActivatedAt
            });

            harness.Db.SaveChanges();

            // Executa 1ª vez o SQL exato da migração
            harness.Db.Database.ExecuteSqlRaw(AddGarantia7DiasAntiabuso.BackfillFirstActivatedAtSql);
            harness.Db.ChangeTracker.Clear();

            var expectedMinA = scenario.TenantAStartDates.Min();
            var subsAFirst = harness.Db.PlanSubscriptions
                .AsNoTracking()
                .Where(s => s.TenantId == tenantA)
                .ToList();
            var subBFirst = harness.Db.PlanSubscriptions
                .AsNoTracking()
                .Single(s => s.ID == prefilledId);

            // Executa 2ª vez (idempotência)
            harness.Db.Database.ExecuteSqlRaw(AddGarantia7DiasAntiabuso.BackfillFirstActivatedAtSql);
            harness.Db.ChangeTracker.Clear();

            var subsASecond = harness.Db.PlanSubscriptions
                .AsNoTracking()
                .Where(s => s.TenantId == tenantA)
                .ToList();
            var subBSecond = harness.Db.PlanSubscriptions
                .AsNoTracking()
                .Single(s => s.ID == prefilledId);

            // Tenant sem assinatura permanece sem registro/nulo
            var noSubExists = harness.Db.PlanSubscriptions
                .AsNoTracking()
                .Any(s => s.TenantId == "tenant-sem-assinatura");

            var allASetToMin = subsAFirst.All(s => s.FirstActivatedAt == expectedMinA)
                && subsASecond.All(s => s.FirstActivatedAt == expectedMinA);
            var bPreserved = subBFirst.FirstActivatedAt == scenario.PreFilledOriginalFirstActivatedAt
                && subBSecond.FirstActivatedAt == scenario.PreFilledOriginalFirstActivatedAt;

            return (allASetToMin && bPreserved && !noSubExists).ToProperty()
                .Label($"allASetToMin={allASetToMin}, bPreserved={bPreserved}, noSubExists={noSubExists}");
        }

        public sealed record BackfillScenario(
            DateTime[] TenantAStartDates,
            DateTime PreFilledOriginalFirstActivatedAt);

        public static class BackfillScenarioArb
        {
            public static Arbitrary<BackfillScenario> Arbitrary()
            {
                var baseDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var offsetGen = Gen.Choose(0, 365 * 24 * 60);

                var datesGen = from count in Gen.Choose(1, 5)
                               from offsets in Gen.ArrayOf(count, offsetGen)
                               select offsets.Select(m => baseDate.AddMinutes(m)).ToArray();

                var prefilledGen = from offset in offsetGen
                                   select baseDate.AddMinutes(offset);

                var gen = from aDates in datesGen
                          from pre in prefilledGen
                          select new BackfillScenario(aDates, pre);

                return gen.ToArbitrary();
            }
        }
    }
}
