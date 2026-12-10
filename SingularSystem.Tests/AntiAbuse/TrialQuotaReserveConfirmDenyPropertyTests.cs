using System;
using System.Collections.Generic;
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
    public sealed class TrialQuotaReserveConfirmDenyPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 2: Reserva, confirmação e recusa da cota do período inicial
        // Validates: Requirements 1.2, 1.3, 1.4, 1.5, 1.8, 1.17
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(QuotaStateArb) })]
        public Property Reserve_confirm_deny_and_already_counted_follow_initial_quota_rules(QuotaStateCase testCase)
        {
            var id = Interlocked.Increment(ref _seq);
            var tenantId = $"tenant-p2-{id}";
            var firstActivated = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(firstActivated.AddHours(24), TimeSpan.Zero));

            _harness.Db.PlanSubscriptions.Add(new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = tenantId,
                PlanType = testCase.PlanType,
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
                new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions()),
                timeProvider: clock);

            var limit = TrialQuotaLimits.For(testCase.OpType);
            var confirmedKeys = new List<string>();

            // Popula confirmadas iniciais
            for (var i = 0; i < testCase.InitialConfirmed; i++)
            {
                var key = testCase.OpType == TrialOperationType.Pdf
                    ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid())
                    : null;
                var res = svc.ReserveAsync(tenantId, testCase.OpType, key).GetAwaiter().GetResult();
                if (res.Outcome != TrialReservationOutcome.Reserved || !res.ReservationId.HasValue)
                    return false.ToProperty().Label("Falha ao criar confirmada inicial.");

                // Antes de confirmar, Counter.Count ainda não incrementou
                var countBeforeConfirm = _harness.Db.TrialQuotaCounters.AsNoTracking()
                    .Single(c => c.TenantId == tenantId && c.OperationType == testCase.OpType).Count;
                if (countBeforeConfirm != i)
                    return false.ToProperty().Label($"ReserveAsync alterou Count antes de confirmar: {countBeforeConfirm} != {i}");

                svc.ConfirmAsync(res.ReservationId.Value).GetAwaiter().GetResult();
                if (key is not null) confirmedKeys.Add(key);
            }

            // Popula reservas ativas iniciais (sem confirmar)
            for (var i = 0; i < testCase.InitialActiveReservations; i++)
            {
                var key = testCase.OpType == TrialOperationType.Pdf
                    ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid())
                    : null;
                var res = svc.ReserveAsync(tenantId, testCase.OpType, key).GetAwaiter().GetResult();
                if (res.Outcome != TrialReservationOutcome.Reserved)
                    return false.ToProperty().Label("Falha ao criar reserva ativa inicial.");
            }

            var usedBefore = testCase.InitialConfirmed + testCase.InitialActiveReservations;

            // Caso 1: repetir chave PDF já confirmada SEMPRE devolve AlreadyCounted mesmo se cota esgotada (Req 1.17)
            if (testCase.OpType == TrialOperationType.Pdf && confirmedKeys.Count > 0)
            {
                var repeatRes = svc.ReserveAsync(tenantId, TrialOperationType.Pdf, confirmedKeys[0]).GetAwaiter().GetResult();
                if (repeatRes.Outcome != TrialReservationOutcome.AlreadyCounted || repeatRes.ReservationId is not null)
                    return false.ToProperty().Label($"Chave já confirmada deveria retornar AlreadyCounted; obteve {repeatRes.Outcome}");
            }

            // Caso 2: nova operação
            var newKey = testCase.OpType == TrialOperationType.Pdf
                ? CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid())
                : null;
            var attempt = svc.ReserveAsync(tenantId, testCase.OpType, newKey).GetAwaiter().GetResult();

            if (usedBefore >= limit)
            {
                var deniedOk = attempt.Outcome == TrialReservationOutcome.Denied
                    && !attempt.Allowed
                    && attempt.ReservationId is null
                    && attempt.UsedCount == limit;
                var countUnchanged = _harness.Db.TrialQuotaCounters.AsNoTracking()
                    .Single(c => c.TenantId == tenantId && c.OperationType == testCase.OpType).Count == testCase.InitialConfirmed;

                return (deniedOk && countUnchanged).ToProperty()
                    .Label($"Esperava Denied com Count={testCase.InitialConfirmed}; outcome={attempt.Outcome}, used={attempt.UsedCount}");
            }

            // Abaixo do limite: Reserved sem alterar Count; depois ConfirmAsync incrementa Count em 1
            var countAfterReserve = _harness.Db.TrialQuotaCounters.AsNoTracking()
                .Single(c => c.TenantId == tenantId && c.OperationType == testCase.OpType).Count;
            if (attempt.Outcome != TrialReservationOutcome.Reserved || !attempt.ReservationId.HasValue || countAfterReserve != testCase.InitialConfirmed)
            {
                return false.ToProperty().Label($"Esperava Reserved sem alterar Count; outcome={attempt.Outcome}, countAfterReserve={countAfterReserve}");
            }

            var confirmOutcome = svc.ConfirmAsync(attempt.ReservationId.Value).GetAwaiter().GetResult();
            var countAfterConfirm = _harness.Db.TrialQuotaCounters.AsNoTracking()
                .Single(c => c.TenantId == tenantId && c.OperationType == testCase.OpType).Count;

            var keyStored = testCase.OpType != TrialOperationType.Pdf
                || _harness.Db.TrialQuotaCountedKeys.AsNoTracking()
                    .Any(k => k.TenantId == tenantId && k.CountingKeyHash == CountingKeyBuilder.ComputeHash(newKey!));

            return (confirmOutcome == TrialConfirmOutcome.Confirmed
                && countAfterConfirm == testCase.InitialConfirmed + 1
                && keyStored).ToProperty()
                .Label($"confirmOutcome={confirmOutcome}, countAfterConfirm={countAfterConfirm}, keyStored={keyStored}");
        }

        public sealed record QuotaStateCase(
            PlanType PlanType,
            TrialOperationType OpType,
            int InitialConfirmed,
            int InitialActiveReservations);

        public static class QuotaStateArb
        {
            public static Arbitrary<QuotaStateCase> Arbitrary()
            {
                var gen = from plan in Gen.Elements(PlanType.Standard, PlanType.Golden, PlanType.Empresa)
                          from op in Gen.Elements(TrialOperationType.Ia, TrialOperationType.Pdf)
                          let limit = TrialQuotaLimits.For(op)
                          from confirmed in Gen.Choose(0, limit)
                          from active in Gen.Choose(0, limit - confirmed)
                          select new QuotaStateCase(plan, op, confirmed, active);

                return gen.ToArbitrary();
            }
        }
    }
}
