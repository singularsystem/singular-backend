using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Models.Entities;
using SingularSystem.Services.TrialQuota;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class TrialQuotaConcurrencyPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 4: Concorrência nunca excede a cota restante; mesma chave concorrente reserva e confirma uma vez
        // Validates: Requirements 1.8
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ConcurrencyCaseArb) })]
        public Property Concurrent_reserves_never_exceed_limit_and_same_pdf_key_shares_single_unit(ConcurrencyCase testCase)
        {
            using var harness = new CheckoutTestHarness(useTempFileSqlite: true);
            var tenantId = "tenant-conc-" + Guid.NewGuid().ToString("N");
            var firstActivated = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(firstActivated.AddHours(12), TimeSpan.Zero));
            var optionsMonitor = new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions());

            harness.Db.PlanSubscriptions.Add(new PlanSubscription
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
            harness.Db.SaveChanges();

            var limit = TrialQuotaLimits.For(testCase.OpType);

            // Pré-popula confirmadas iniciais
            for (var i = 0; i < testCase.InitialConfirmed; i++)
            {
                using var scope = harness.ServiceProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var svc = new TrialQuotaService(db, new TrialWindowService(db), optionsMonitor, timeProvider: clock);
                var k = testCase.OpType == TrialOperationType.Pdf ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid()) : null;
                var r = svc.ReserveAsync(tenantId, testCase.OpType, k).GetAwaiter().GetResult();
                svc.ConfirmAsync(r.ReservationId!.Value).GetAwaiter().GetResult();
            }

            var remaining = limit - testCase.InitialConfirmed;

            if (testCase.SamePdfKeyMode && testCase.OpType == TrialOperationType.Pdf && remaining >= 1)
            {
                // Solicitações concorrentes com a MESMA chave PDF: todas aceitas e ocupam 1 unidade no total
                var sharedKey = CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid());
                var gate = new SemaphoreSlim(1, 1);

                var tasks = Enumerable.Range(0, testCase.ConcurrencyCount).Select(_ => Task.Run(async () =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        using var scope = harness.ServiceProvider.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                        var svc = new TrialQuotaService(db, new TrialWindowService(db), optionsMonitor, timeProvider: clock);
                        return await svc.ReserveAsync(tenantId, TrialOperationType.Pdf, sharedKey);
                    }
                    finally
                    {
                        gate.Release();
                    }
                })).ToArray();

                var results = Task.WhenAll(tasks).GetAwaiter().GetResult();
                var allAllowed = results.All(r => r.Allowed && r.ReservationId.HasValue);

                var confirmCount = 0;
                var alreadyCount = 0;
                if (testCase.ConfirmAtLeastOneSibling)
                {
                    foreach (var r in results)
                    {
                        using var scope = harness.ServiceProvider.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                        var svc = new TrialQuotaService(db, new TrialWindowService(db), optionsMonitor, timeProvider: clock);
                        var c = svc.ConfirmAsync(r.ReservationId!.Value).GetAwaiter().GetResult();
                        if (c == TrialConfirmOutcome.Confirmed) confirmCount++;
                        if (c == TrialConfirmOutcome.AlreadyConfirmed) alreadyCount++;
                    }
                }
                else
                {
                    foreach (var r in results)
                    {
                        using var scope = harness.ServiceProvider.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                        var svc = new TrialQuotaService(db, new TrialWindowService(db), optionsMonitor, timeProvider: clock);
                        svc.ReleaseAsync(r.ReservationId!.Value).GetAwaiter().GetResult();
                    }
                }

                using var verifyScope = harness.ServiceProvider.CreateScope();
                var vdb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var finalCount = vdb.TrialQuotaCounters.AsNoTracking()
                    .Single(c => c.TenantId == tenantId && c.OperationType == TrialOperationType.Pdf).Count;

                var expectedFinal = testCase.ConfirmAtLeastOneSibling ? testCase.InitialConfirmed + 1 : testCase.InitialConfirmed;
                var siblingOk = allAllowed
                    && finalCount == expectedFinal
                    && (!testCase.ConfirmAtLeastOneSibling || (confirmCount == 1 && alreadyCount == results.Length - 1));

                return siblingOk.ToProperty()
                    .Label($"sameKey: allAllowed={allAllowed}, finalCount={finalCount}, expected={expectedFinal}, conf={confirmCount}, already={alreadyCount}");
            }
            else
            {
                // N solicitações concorrentes com chaves distintas
                var gate = new SemaphoreSlim(1, 1);
                var tasks = Enumerable.Range(0, testCase.ConcurrencyCount).Select(_ => Task.Run(async () =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        using var scope = harness.ServiceProvider.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                        var svc = new TrialQuotaService(db, new TrialWindowService(db), optionsMonitor, timeProvider: clock);
                        var k = testCase.OpType == TrialOperationType.Pdf ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid()) : null;
                        return await svc.ReserveAsync(tenantId, testCase.OpType, k);
                    }
                    finally
                    {
                        gate.Release();
                    }
                })).ToArray();

                var results = Task.WhenAll(tasks).GetAwaiter().GetResult();
                var reserved = results.Where(r => r.Outcome == TrialReservationOutcome.Reserved).ToList();
                var denied = results.Where(r => r.Outcome == TrialReservationOutcome.Denied).ToList();

                var acceptedMatchesRemaining = reserved.Count == Math.Min(remaining, testCase.ConcurrencyCount)
                    && denied.Count == testCase.ConcurrencyCount - reserved.Count;

                // Confirma metade e devolve a outra metade
                for (var i = 0; i < reserved.Count; i++)
                {
                    using var scope = harness.ServiceProvider.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var svc = new TrialQuotaService(db, new TrialWindowService(db), optionsMonitor, timeProvider: clock);
                    if (i % 2 == 0)
                        svc.ConfirmAsync(reserved[i].ReservationId!.Value).GetAwaiter().GetResult();
                    else
                        svc.ReleaseAsync(reserved[i].ReservationId!.Value).GetAwaiter().GetResult();
                }

                using var verifyScope = harness.ServiceProvider.CreateScope();
                var vdb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var counter = vdb.TrialQuotaCounters.AsNoTracking()
                    .FirstOrDefault(c => c.TenantId == tenantId && c.OperationType == testCase.OpType);
                var confirmedFinal = counter?.Count ?? 0;
                var activeFinal = vdb.TrialQuotaReservations.AsNoTracking()
                    .Count(r => r.TenantId == tenantId && r.OperationType == testCase.OpType && r.State == TrialReservationState.Reserved && r.ExpiresAtUtc > clock.GetUtcNow().UtcDateTime);

                return (acceptedMatchesRemaining && confirmedFinal + activeFinal <= limit).ToProperty()
                    .Label($"reserved={reserved.Count}, remaining={remaining}, confirmedFinal={confirmedFinal}, activeFinal={activeFinal}, limit={limit}");
            }
        }

        public sealed record ConcurrencyCase(
            TrialOperationType OpType,
            int InitialConfirmed,
            int ConcurrencyCount,
            bool SamePdfKeyMode,
            bool ConfirmAtLeastOneSibling);

        public static class ConcurrencyCaseArb
        {
            public static Arbitrary<ConcurrencyCase> Arbitrary()
            {
                var gen = from op in Gen.Elements(TrialOperationType.Ia, TrialOperationType.Pdf)
                          let limit = TrialQuotaLimits.For(op)
                          from initial in Gen.Choose(0, limit)
                          from n in Gen.Choose(2, 6)
                          from sameKey in Arb.Default.Bool().Generator
                          from confirmSibling in Arb.Default.Bool().Generator
                          select new ConcurrencyCase(op, initial, n, sameKey, confirmSibling);
                return gen.ToArbitrary();
            }
        }
    }
}
