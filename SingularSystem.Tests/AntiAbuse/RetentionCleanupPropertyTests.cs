using System;
using System.Linq;
using System.Text;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class RetentionCleanupPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 29: A Rotina_Limpeza remove/anonimiza todos e apenas os registros expirados, de forma idempotente, preservando o trilho de auditoria
        // Validates: Requirements 13.5, 13.6, 13.7, 13.10, 13.13
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(CleanupScenarioArb) })]
        public Property Cleanup_removes_or_anonymizes_only_expired_records_idempotently_and_preserves_audit_trail(CleanupScenario scenario)
        {
            using var harness = new CheckoutTestHarness();
            var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
            var options = new CheckoutOptions
            {
                Retention = new CheckoutRetentionOptions
                {
                    MonthsToExpire = 12,
                    BatchSize = scenario.BatchSize,
                    MaxBatchesPerRun = 50
                }
            };

            // Seed CheckoutAuditEvent pré-existente (nunca pode ser alterado ou removido!)
            var auditEvent = harness.AuditTrail.RecordReceptionAsync(
                "Kiwify",
                "ord-audit-immutable",
                "order_approved",
                "198.51.100.1",
                CheckoutAuditEvent.ResultAceito,
                Encoding.UTF8.GetBytes("{\"order_id\":\"ord-audit-immutable\"}"),
                receivedAtUtc: now.AddMonths(-24)).GetAwaiter().GetResult();

            var auditCipherBefore = auditEvent.EncryptedPayload;
            var auditCountBefore = harness.Db.CheckoutAuditEvents.AsNoTracking().Count();

            // Seed RefundRecords (expirados e não expirados)
            for (var i = 0; i < scenario.ExpiredRefunds; i++)
            {
                harness.Db.RefundRecords.Add(new RefundRecord
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = $"ref-exp-{i}",
                    TenantId = $"t-exp-{i}",
                    HashCpf = $"{i:x64}"[..64],
                    Origin = RefundOrigin.Reembolso,
                    OccurredAtUtc = now.AddMonths(-12).AddSeconds(-i)
                });
            }
            for (var i = 0; i < scenario.ActiveRefunds; i++)
            {
                harness.Db.RefundRecords.Add(new RefundRecord
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = $"ref-act-{i}",
                    TenantId = $"t-act-{i}",
                    HashCpf = $"{(i + 1000):x64}"[..64],
                    Origin = RefundOrigin.Reembolso,
                    OccurredAtUtc = now.AddMonths(-12).AddSeconds(1 + i)
                });
            }

            // Seed RefundSeriesAlerts
            for (var i = 0; i < scenario.ExpiredAlerts; i++)
            {
                harness.Db.RefundSeriesAlerts.Add(new RefundSeriesAlert
                {
                    Id = Guid.NewGuid(),
                    KeyType = RefundAlertKeyType.Domain,
                    KeyValue = $"exp-{i}.edu.br",
                    RefundCount = 2,
                    ExternalOrderIdsJson = "[\"o1\",\"o2\"]",
                    FirstRefundAtUtc = now.AddMonths(-15),
                    LastRefundAtUtc = now.AddMonths(-12).AddSeconds(-i)
                });
            }
            for (var i = 0; i < scenario.ActiveAlerts; i++)
            {
                harness.Db.RefundSeriesAlerts.Add(new RefundSeriesAlert
                {
                    Id = Guid.NewGuid(),
                    KeyType = RefundAlertKeyType.Domain,
                    KeyValue = $"act-{i}.edu.br",
                    RefundCount = 2,
                    ExternalOrderIdsJson = "[\"o1\",\"o2\"]",
                    FirstRefundAtUtc = now.AddMonths(-2),
                    LastRefundAtUtc = now.AddMonths(-12).AddSeconds(1 + i)
                });
            }

            // Seed BlockReleaseGrants
            for (var i = 0; i < scenario.ExpiredGrants; i++)
            {
                harness.Db.BlockReleaseGrants.Add(new BlockReleaseGrant
                {
                    Id = Guid.NewGuid(),
                    HashCpf = $"{(i + 2000):x64}"[..64],
                    ExternalOrderId = $"gr-exp-{i}",
                    AdminUserId = "admin-1",
                    Reason = "Motivo valido",
                    GrantedAtUtc = now.AddMonths(-12).AddSeconds(-i)
                });
            }
            for (var i = 0; i < scenario.ActiveGrants; i++)
            {
                harness.Db.BlockReleaseGrants.Add(new BlockReleaseGrant
                {
                    Id = Guid.NewGuid(),
                    HashCpf = $"{(i + 3000):x64}"[..64],
                    ExternalOrderId = $"gr-act-{i}",
                    AdminUserId = "admin-1",
                    Reason = "Motivo valido",
                    GrantedAtUtc = now.AddMonths(-12).AddSeconds(1 + i)
                });
            }

            // Seed BlockedPurchases (expiradas devem ser anonimizadas, preservando ExternalOrderId e datas)
            for (var i = 0; i < scenario.ExpiredBlocked; i++)
            {
                harness.Db.BlockedPurchases.Add(new BlockedPurchase
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = $"blk-exp-{i}",
                    HashCpf = $"{(i + 4000):x64}"[..64],
                    MatchedRefundRecordId = Guid.NewGuid(),
                    CheckoutAuditEventId = auditEvent.Id,
                    ProvisionedTenantId = $"ten-{i}",
                    BlockedAtUtc = now.AddMonths(-12).AddSeconds(-i),
                    RefundedAtUtc = now.AddMonths(-11),
                    ReleasedOrRefundedBy = "sistema/webhook",
                    UpdatedAtUtc = now.AddMonths(-12)
                });
            }
            for (var i = 0; i < scenario.ActiveBlocked; i++)
            {
                harness.Db.BlockedPurchases.Add(new BlockedPurchase
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = $"blk-act-{i}",
                    HashCpf = $"{(i + 5000):x64}"[..64],
                    MatchedRefundRecordId = Guid.NewGuid(),
                    CheckoutAuditEventId = auditEvent.Id,
                    BlockedAtUtc = now.AddMonths(-12).AddSeconds(1 + i),
                    UpdatedAtUtc = now.AddMonths(-1)
                });
            }

            // Seed TrialQuotaReservations (velhas > 24h vs recentes)
            for (var i = 0; i < scenario.OldReservations; i++)
            {
                harness.Db.TrialQuotaReservations.Add(new TrialQuotaReservation
                {
                    Id = Guid.NewGuid(),
                    TenantId = $"t-res-{i}",
                    OperationType = TrialOperationType.Ia,
                    State = TrialReservationState.Released,
                    ReservedAtUtc = now.AddHours(-30),
                    ExpiresAtUtc = now.AddHours(-29),
                    ResolvedAtUtc = now.AddHours(-25)
                });
            }
            harness.Db.TrialQuotaReservations.Add(new TrialQuotaReservation
            {
                Id = Guid.NewGuid(),
                TenantId = "t-res-recent",
                OperationType = TrialOperationType.Ia,
                State = TrialReservationState.Reserved,
                ReservedAtUtc = now.AddHours(-1),
                ExpiresAtUtc = now.AddHours(-1).AddMinutes(5)
            });

            harness.Db.SaveChanges();
            harness.Db.ChangeTracker.Clear();

            var job = new RetentionCleanupJob(
                harness.Db,
                new MutableOptionsMonitor<CheckoutOptions>(options),
                auditTrail: harness.AuditTrail,
                timeProvider: clock);

            // 1ª execução
            var run1 = job.ExecuteWithSummaryAsync().GetAwaiter().GetResult();

            var remainingRefunds = harness.Db.RefundRecords.AsNoTracking().ToList();
            var remainingAlerts = harness.Db.RefundSeriesAlerts.AsNoTracking().ToList();
            var remainingGrants = harness.Db.BlockReleaseGrants.AsNoTracking().ToList();
            var allBlocked = harness.Db.BlockedPurchases.AsNoTracking().ToList();
            var remainingReservations = harness.Db.TrialQuotaReservations.AsNoTracking().ToList();

            var expiredBlockedAfter = allBlocked.Where(b => b.ExternalOrderId.StartsWith("blk-exp-")).ToList();
            var activeBlockedAfter = allBlocked.Where(b => b.ExternalOrderId.StartsWith("blk-act-")).ToList();

            var anonymizedCorrectly = expiredBlockedAfter.Count == scenario.ExpiredBlocked
                && expiredBlockedAfter.All(b =>
                    b.HashCpf is null &&
                    b.MatchedRefundRecordId is null &&
                    b.CheckoutAuditEventId is null &&
                    b.ProvisionedTenantId is null &&
                    b.RefundedAtUtc is not null &&
                    b.ReleasedOrRefundedBy == "sistema/webhook");

            var activeBlockedIntact = activeBlockedAfter.Count == scenario.ActiveBlocked
                && activeBlockedAfter.All(b => b.HashCpf is not null && b.MatchedRefundRecordId is not null);

            // 2ª execução imediata: idempotente (zero tratados!)
            var run2 = job.ExecuteWithSummaryAsync().GetAwaiter().GetResult();

            var auditAfter = harness.Db.CheckoutAuditEvents.AsNoTracking().Single(e => e.Id == auditEvent.Id);
            var auditCountAfter = harness.Db.CheckoutAuditEvents.AsNoTracking().Count();
            var cleanupLogExists = harness.Db.Logs.AsNoTracking()
                .Any(l => l.EntityType == RetentionCleanupJob.CategoryRetentionCleanup);

            var ok = !run1.HadFailures
                && run1.RemovedRefundRecords == scenario.ExpiredRefunds
                && run1.RemovedRefundSeriesAlerts == scenario.ExpiredAlerts
                && run1.RemovedBlockReleaseGrants == scenario.ExpiredGrants
                && run1.AnonymizedBlockedPurchases == scenario.ExpiredBlocked
                && run1.RemovedTrialQuotaReservations == scenario.OldReservations
                && remainingRefunds.Count == scenario.ActiveRefunds
                && remainingAlerts.Count == scenario.ActiveAlerts
                && remainingGrants.Count == scenario.ActiveGrants
                && anonymizedCorrectly
                && activeBlockedIntact
                && remainingReservations.Count == 1
                && run2.RemovedRefundRecords == 0
                && run2.RemovedRefundSeriesAlerts == 0
                && run2.RemovedBlockReleaseGrants == 0
                && run2.AnonymizedBlockedPurchases == 0
                && run2.RemovedTrialQuotaReservations == 0
                && auditCountAfter == auditCountBefore
                && auditAfter.EncryptedPayload.SequenceEqual(auditCipherBefore)
                && cleanupLogExists;

            return ok.ToProperty().Label($"run1={run1}, run2={run2}, anon={anonymizedCorrectly}, activeBlk={activeBlockedIntact}");
        }

        public sealed record CleanupScenario(
            int BatchSize,
            int ExpiredRefunds,
            int ActiveRefunds,
            int ExpiredAlerts,
            int ActiveAlerts,
            int ExpiredGrants,
            int ActiveGrants,
            int ExpiredBlocked,
            int ActiveBlocked,
            int OldReservations);

        public static class CleanupScenarioArb
        {
            public static Arbitrary<CleanupScenario> Arbitrary()
            {
                // Inclui tamanhos > BatchSize (ex.: BatchSize 2 ou 3 com até 7 registros) para exercitar múltiplos lotes!
                var gen = from batchSize in Gen.Elements(2, 3, 4)
                          from expRef in Gen.Choose(0, 7)
                          from actRef in Gen.Choose(0, 3)
                          from expAl in Gen.Choose(0, 5)
                          from actAl in Gen.Choose(0, 2)
                          from expGr in Gen.Choose(0, 5)
                          from actGr in Gen.Choose(0, 2)
                          from expBlk in Gen.Choose(0, 6)
                          from actBlk in Gen.Choose(0, 2)
                          from oldRes in Gen.Choose(0, 5)
                          select new CleanupScenario(batchSize, expRef, actRef, expAl, actAl, expGr, actGr, expBlk, actBlk, oldRes);

                return gen.ToArbitrary();
            }
        }
    }
}
