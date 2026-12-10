using System;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class RetentionCleanupPartialFailurePropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 30: Falha parcial na limpeza preserva os registros não tratados para a próxima execução
        // Validates: Requirements 13.8
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(PartialFailureScenarioArb) })]
        public Property Partial_batch_failure_preserves_unprocessed_records_and_continues_other_types(PartialFailureScenario scenario)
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

            // Total de RefundRecords expirados garante >= FailOnBatch lotes
            var totalExpiredRefunds = scenario.BatchSize * scenario.FailOnBatch + scenario.ExtraRefunds;
            for (var i = 0; i < totalExpiredRefunds; i++)
            {
                harness.Db.RefundRecords.Add(new RefundRecord
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = $"pf-ref-{i}",
                    TenantId = $"t-pf-{i}",
                    HashCpf = $"{i:x64}"[..64],
                    Origin = RefundOrigin.Reembolso,
                    OccurredAtUtc = now.AddMonths(-13).AddMinutes(i)
                });
            }

            // Também cria BlockedPurchases expiradas (outro tipo de entidade que DEVE continuar mesmo com falha em RefundRecord)
            for (var i = 0; i < scenario.ExpiredBlocked; i++)
            {
                harness.Db.BlockedPurchases.Add(new BlockedPurchase
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = $"pf-blk-{i}",
                    HashCpf = $"{(i + 9000):x64}"[..64],
                    MatchedRefundRecordId = Guid.NewGuid(),
                    BlockedAtUtc = now.AddMonths(-14).AddMinutes(i),
                    UpdatedAtUtc = now.AddMonths(-14)
                });
            }

            harness.Db.SaveChanges();
            harness.Db.ChangeTracker.Clear();

            var job = new RetentionCleanupJob(
                harness.Db,
                new MutableOptionsMonitor<CheckoutOptions>(options),
                auditTrail: harness.AuditTrail,
                timeProvider: clock)
            {
                OnBeforeBatchCommitForTesting = (entity, batchNum) =>
                {
                    if (entity == nameof(RefundRecord) && batchNum == scenario.FailOnBatch)
                    {
                        throw new InvalidOperationException("Falha simulada no lote de retenção");
                    }
                }
            };

            // 1ª execução com falha no lote FailOnBatch de RefundRecord
            var run1 = job.ExecuteWithSummaryAsync().GetAwaiter().GetResult();

            var expectedRemovedRun1 = scenario.BatchSize * (scenario.FailOnBatch - 1);
            var expectedRemainingAfterRun1 = totalExpiredRefunds - expectedRemovedRun1;
            var actualRemainingAfterRun1 = harness.Db.RefundRecords.AsNoTracking().Count();

            // Outro tipo (BlockedPurchase) continuou normalmente!
            var blockedAnonymizedRun1 = harness.Db.BlockedPurchases.AsNoTracking()
                .Count(b => b.HashCpf == null);

            // Diagnóstico de falha parcial registrado sem dado pessoal
            var failureLog = harness.Db.Logs.AsNoTracking()
                .FirstOrDefault(l => l.EntityType == RetentionCleanupJob.CategoryRetentionCleanup);

            // 2ª execução sem falha processa exatamente o restante!
            job.OnBeforeBatchCommitForTesting = null;
            var run2 = job.ExecuteWithSummaryAsync().GetAwaiter().GetResult();
            var remainingAfterRun2 = harness.Db.RefundRecords.AsNoTracking().Count();

            var ok = run1.HadFailures
                && run1.FailedBatches == 1
                && run1.RemovedRefundRecords == expectedRemovedRun1
                && actualRemainingAfterRun1 == expectedRemainingAfterRun1
                && blockedAnonymizedRun1 == scenario.ExpiredBlocked
                && failureLog is not null
                && !run2.HadFailures
                && run2.RemovedRefundRecords == expectedRemainingAfterRun1
                && remainingAfterRun2 == 0;

            return ok.ToProperty().Label(
                $"run1Removed={run1.RemovedRefundRecords}/{expectedRemovedRun1}, rem1={actualRemainingAfterRun1}/{expectedRemainingAfterRun1}, blkAnon={blockedAnonymizedRun1}/{scenario.ExpiredBlocked}, run2Removed={run2.RemovedRefundRecords}, rem2={remainingAfterRun2}");
        }

        public sealed record PartialFailureScenario(int BatchSize, int FailOnBatch, int ExtraRefunds, int ExpiredBlocked);

        public static class PartialFailureScenarioArb
        {
            public static Arbitrary<PartialFailureScenario> Arbitrary()
            {
                var gen = from batchSize in Gen.Elements(2, 3)
                          from failOnBatch in Gen.Choose(1, 3)
                          from extra in Gen.Choose(0, 3)
                          from expBlk in Gen.Choose(1, 4)
                          select new PartialFailureScenario(batchSize, failOnBatch, extra, expBlk);

                return gen.ToArbitrary();
            }
        }
    }
}
