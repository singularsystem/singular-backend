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
    public sealed class TrialQuotaConsumeOnSuccessPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 34: A unidade só é consumida em sucesso; falha, cancelamento e expiração devolvem
        // Validates: Requirements 1.4, 1.5, 1.21, 1.22, 1.23
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(OutcomeCaseArb) })]
        public Property Unit_is_consumed_only_on_success_and_returned_on_release_failure_or_expiration(OutcomeCase testCase)
        {
            var id = Interlocked.Increment(ref _seq);
            var tenantId = $"tenant-p34-{id}";
            var firstActivated = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(firstActivated.AddHours(4), TimeSpan.Zero));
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
            // Preenche até limit - 1 confirmadas para que reste exatamente 1 unidade
            for (var i = 0; i < limit - 1; i++)
            {
                var k = testCase.OpType == TrialOperationType.Pdf ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid()) : null;
                var r = svc.ReserveAsync(tenantId, testCase.OpType, k).GetAwaiter().GetResult();
                svc.ConfirmAsync(r.ReservationId!.Value).GetAwaiter().GetResult();
            }

            var targetKey = testCase.OpType == TrialOperationType.Pdf ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid()) : null;
            var reserved = svc.ReserveAsync(tenantId, testCase.OpType, targetKey).GetAwaiter().GetResult();
            if (reserved.Outcome != TrialReservationOutcome.Reserved || !reserved.ReservationId.HasValue)
            {
                return false.ToProperty().Label("Deveria reservar a última unidade disponível.");
            }

            // Enquanto ativa, nova reserva distinta é Denied
            var probeKey = testCase.OpType == TrialOperationType.Pdf ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid()) : null;
            var whileActiveProbe = svc.ReserveAsync(tenantId, testCase.OpType, probeKey).GetAwaiter().GetResult();
            if (whileActiveProbe.Outcome != TrialReservationOutcome.Denied)
            {
                return false.ToProperty().Label("Enquanto reserva está ativa, cota deveria estar cheia (Denied).");
            }

            switch (testCase.Path)
            {
                case OutcomePath.ConfirmSuccess:
                {
                    var c1 = svc.ConfirmAsync(reserved.ReservationId.Value).GetAwaiter().GetResult();
                    // Idempotente ao repetir ConfirmAsync
                    var c2 = svc.ConfirmAsync(reserved.ReservationId.Value).GetAwaiter().GetResult();
                    var finalCount = _harness.Db.TrialQuotaCounters.AsNoTracking()
                        .Single(c => c.TenantId == tenantId && c.OperationType == testCase.OpType).Count;

                    return (c1 == TrialConfirmOutcome.Confirmed
                        && c2 == TrialConfirmOutcome.AlreadyConfirmed
                        && finalCount == limit).ToProperty()
                        .Label($"ConfirmSuccess: c1={c1}, c2={c2}, finalCount={finalCount}");
                }

                case OutcomePath.ReleaseOnFailure:
                {
                    svc.ReleaseAsync(reserved.ReservationId.Value).GetAwaiter().GetResult();
                    // Idempotente ao repetir ReleaseAsync
                    svc.ReleaseAsync(reserved.ReservationId.Value).GetAwaiter().GetResult();

                    var countAfterRelease = _harness.Db.TrialQuotaCounters.AsNoTracking()
                        .Single(c => c.TenantId == tenantId && c.OperationType == testCase.OpType).Count;
                    var afterProbe = svc.ReserveAsync(tenantId, testCase.OpType, probeKey).GetAwaiter().GetResult();
                    if (afterProbe.ReservationId.HasValue)
                        svc.ReleaseAsync(afterProbe.ReservationId.Value).GetAwaiter().GetResult();

                    return (countAfterRelease == limit - 1 && afterProbe.Outcome == TrialReservationOutcome.Reserved).ToProperty()
                        .Label($"ReleaseOnFailure: count={countAfterRelease}, afterProbe={afterProbe.Outcome}");
                }

                case OutcomePath.LazyExpiration:
                {
                    // Avança exatamente até ExpiresAtUtc -> devolvida sem ação
                    clock.Advance(TimeSpan.FromMinutes(5));
                    var countAfterExpire = _harness.Db.TrialQuotaCounters.AsNoTracking()
                        .Single(c => c.TenantId == tenantId && c.OperationType == testCase.OpType).Count;
                    var afterProbe = svc.ReserveAsync(tenantId, testCase.OpType, probeKey).GetAwaiter().GetResult();
                    if (afterProbe.ReservationId.HasValue)
                        svc.ReleaseAsync(afterProbe.ReservationId.Value).GetAwaiter().GetResult();

                    return (countAfterExpire == limit - 1 && afterProbe.Outcome == TrialReservationOutcome.Reserved).ToProperty()
                        .Label($"LazyExpiration: count={countAfterExpire}, afterProbe={afterProbe.Outcome}");
                }

                case OutcomePath.ReleaseFailsThenExpires:
                default:
                {
                    svc.OnBeforeReleaseSaveForTesting = _ => throw new InvalidOperationException("Falha simulada no banco durante Release");
                    // Nunca deve lançar ao chamador!
                    svc.ReleaseAsync(reserved.ReservationId.Value).GetAwaiter().GetResult();
                    svc.OnBeforeReleaseSaveForTesting = null;

                    var diagLogged = _harness.Db.Logs.AsNoTracking()
                        .Any(l => l.EntityType == TrialQuotaService.CategoryQuotaReleaseFailure
                               && l.EntityID == reserved.ReservationId.Value);

                    // Após TTL, a unidade volta automaticamente
                    clock.Advance(TimeSpan.FromMinutes(5));
                    var afterProbe = svc.ReserveAsync(tenantId, testCase.OpType, probeKey).GetAwaiter().GetResult();
                    if (afterProbe.ReservationId.HasValue)
                        svc.ReleaseAsync(afterProbe.ReservationId.Value).GetAwaiter().GetResult();

                    return (diagLogged && afterProbe.Outcome == TrialReservationOutcome.Reserved).ToProperty()
                        .Label($"ReleaseFailsThenExpires: diagLogged={diagLogged}, afterProbe={afterProbe.Outcome}");
                }
            }
        }

        public enum OutcomePath
        {
            ConfirmSuccess,
            ReleaseOnFailure,
            LazyExpiration,
            ReleaseFailsThenExpires
        }

        public sealed record OutcomeCase(TrialOperationType OpType, OutcomePath Path);

        public static class OutcomeCaseArb
        {
            public static Arbitrary<OutcomeCase> Arbitrary()
            {
                var gen = from op in Gen.Elements(TrialOperationType.Ia, TrialOperationType.Pdf)
                          from path in Gen.Elements(
                              OutcomePath.ConfirmSuccess,
                              OutcomePath.ReleaseOnFailure,
                              OutcomePath.LazyExpiration,
                              OutcomePath.ReleaseFailsThenExpires)
                          select new OutcomeCase(op, path);
                return gen.ToArbitrary();
            }
        }
    }
}
