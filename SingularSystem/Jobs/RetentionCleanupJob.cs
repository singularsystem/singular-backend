using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Services.Antifraud;

namespace SingularSystem.Jobs
{
    public sealed record RetentionCleanupSummary(
        int RemovedRefundRecords,
        int RemovedRefundSeriesAlerts,
        int RemovedBlockReleaseGrants,
        int AnonymizedBlockedPurchases,
        int RemovedTrialQuotaReservations,
        int FailedBatches,
        bool HadFailures,
        int RemovedOperationalLogs = 0,
        int RemovedNotifications = 0,
        int AnonymizedExpiredStudents = 0);

    public interface IRetentionCleanupJob
    {
        Task ExecuteAsync(CancellationToken cancellationToken = default);
        Task<RetentionCleanupSummary> ExecuteWithSummaryAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Job recorrente diário de limpeza da Retenção_Máxima de 12 meses e higiene de reservas de cota > 24 h
    /// (Req 13.1–13.13, Properties 28, 29, 30).
    /// - Fila dedicada <c>checkout-retention</c> (não compete com <c>checkout</c> / <c>checkout-email</c>).
    /// - Lotes configuráveis (padrão 200, limite de 50 lotes por tipo por execução), com transação própria por lote.
    /// - Falha em um lote é isolada, registrada sem dado pessoal, e não impede os demais tipos.
    /// - Jamais altera ou exclui registros imutáveis de <see cref="CheckoutAuditEvent"/>.
    /// </summary>
    [Queue(CheckoutJobIds.CheckoutRetentionQueue)]
    public sealed class RetentionCleanupJob : IRetentionCleanupJob
    {
        public const string CategoryRetentionCleanup = "CheckoutRetentionCleanup";

        private readonly AppDbContext _db;
        private readonly IOptionsMonitor<CheckoutOptions> _optionsMonitor;
        private readonly ICheckoutAuditTrailService? _auditTrail;
        private readonly ILogger<RetentionCleanupJob> _logger;
        private readonly TimeProvider _timeProvider;
        private readonly IOptionsMonitor<RetentionPolicyOptions>? _lgpdRetentionOptions;

        /// <summary>
        /// Hook opcional para injeção de falha controlada antes do commit de um lote específico (Property 30).
        /// Parâmetros: (entityTypeName, batchNumberStartingAt1).
        /// </summary>
        internal Action<string, int>? OnBeforeBatchCommitForTesting { get; set; }

        public RetentionCleanupJob(
            AppDbContext db,
            IOptionsMonitor<CheckoutOptions> optionsMonitor,
            ICheckoutAuditTrailService? auditTrail = null,
            ILogger<RetentionCleanupJob>? logger = null,
            TimeProvider? timeProvider = null,
            IOptionsMonitor<RetentionPolicyOptions>? lgpdRetentionOptions = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
            _auditTrail = auditTrail;
            _logger = logger ?? NullLogger<RetentionCleanupJob>.Instance;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _lgpdRetentionOptions = lgpdRetentionOptions;
        }

        public async Task ExecuteAsync(CancellationToken cancellationToken = default)
        {
            await ExecuteWithSummaryAsync(cancellationToken);
        }

        public async Task<RetentionCleanupSummary> ExecuteWithSummaryAsync(CancellationToken cancellationToken = default)
        {
            var options = _optionsMonitor.CurrentValue ?? new CheckoutOptions();
            var retention = options.Retention ?? new CheckoutRetentionOptions();
            var monthsToExpire = Math.Max(1, retention.MonthsToExpire);
            var batchSize = Math.Max(1, retention.BatchSize);
            var maxBatches = Math.Max(1, retention.MaxBatchesPerRun);
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var reservationCutoff = now.AddHours(-24);
            // Pré-filtro conservador em SQL (+2 dias para compensar meses com 28–31 dias), seguido pela função exata RetentionPolicy.IsExpired
            var sqlConservativeCutoff = now.AddMonths(-monthsToExpire).AddDays(2);

            var failedBatches = 0;
            var failures = new List<string>();

            var removedRefunds = await ProcessEntityBatchesAsync(
                entityName: nameof(RefundRecord),
                batchSize: batchSize,
                maxBatches: maxBatches,
                selectBatchAsync: async (ct) =>
                {
                    var candidates = await _db.RefundRecords
                        .Where(r => r.OccurredAtUtc <= sqlConservativeCutoff)
                        .OrderBy(r => r.OccurredAtUtc)
                        .ThenBy(r => r.Id)
                        .Take(batchSize * 2)
                        .ToListAsync(ct);

                    return candidates
                        .Where(r => RetentionPolicy.IsExpired(r.OccurredAtUtc, now, monthsToExpire))
                        .Take(batchSize)
                        .ToList();
                },
                applyBatch: batch => _db.RefundRecords.RemoveRange(batch),
                onBatchFailed: (batchNum, ex) =>
                {
                    failedBatches++;
                    failures.Add($"{nameof(RefundRecord)}#batch{batchNum}:{ex.GetType().Name}");
                },
                cancellationToken);

            var removedAlerts = await ProcessEntityBatchesAsync(
                entityName: nameof(RefundSeriesAlert),
                batchSize: batchSize,
                maxBatches: maxBatches,
                selectBatchAsync: async (ct) =>
                {
                    var candidates = await _db.RefundSeriesAlerts
                        .Where(a => a.LastRefundAtUtc <= sqlConservativeCutoff)
                        .OrderBy(a => a.LastRefundAtUtc)
                        .ThenBy(a => a.Id)
                        .Take(batchSize * 2)
                        .ToListAsync(ct);

                    return candidates
                        .Where(a => RetentionPolicy.IsExpired(a.LastRefundAtUtc, now, monthsToExpire))
                        .Take(batchSize)
                        .ToList();
                },
                applyBatch: batch => _db.RefundSeriesAlerts.RemoveRange(batch),
                onBatchFailed: (batchNum, ex) =>
                {
                    failedBatches++;
                    failures.Add($"{nameof(RefundSeriesAlert)}#batch{batchNum}:{ex.GetType().Name}");
                },
                cancellationToken);

            var removedGrants = await ProcessEntityBatchesAsync(
                entityName: nameof(BlockReleaseGrant),
                batchSize: batchSize,
                maxBatches: maxBatches,
                selectBatchAsync: async (ct) =>
                {
                    var candidates = await _db.BlockReleaseGrants
                        .Where(g => g.GrantedAtUtc <= sqlConservativeCutoff)
                        .OrderBy(g => g.GrantedAtUtc)
                        .ThenBy(g => g.Id)
                        .Take(batchSize * 2)
                        .ToListAsync(ct);

                    return candidates
                        .Where(g => RetentionPolicy.IsExpired(g.GrantedAtUtc, now, monthsToExpire))
                        .Take(batchSize)
                        .ToList();
                },
                applyBatch: batch => _db.BlockReleaseGrants.RemoveRange(batch),
                onBatchFailed: (batchNum, ex) =>
                {
                    failedBatches++;
                    failures.Add($"{nameof(BlockReleaseGrant)}#batch{batchNum}:{ex.GetType().Name}");
                },
                cancellationToken);

            var anonymizedBlocked = await ProcessEntityBatchesAsync(
                entityName: nameof(BlockedPurchase),
                batchSize: batchSize,
                maxBatches: maxBatches,
                selectBatchAsync: async (ct) =>
                {
                    var candidates = await _db.BlockedPurchases
                        .Where(b =>
                            b.BlockedAtUtc <= sqlConservativeCutoff &&
                            (b.HashCpf != null ||
                             b.MatchedRefundRecordId != null ||
                             b.CheckoutAuditEventId != null ||
                             b.ProvisionedTenantId != null))
                        .OrderBy(b => b.BlockedAtUtc)
                        .ThenBy(b => b.Id)
                        .Take(batchSize * 2)
                        .ToListAsync(ct);

                    return candidates
                        .Where(b => RetentionPolicy.IsExpired(b.BlockedAtUtc, now, monthsToExpire))
                        .Take(batchSize)
                        .ToList();
                },
                applyBatch: batch =>
                {
                    foreach (var item in batch)
                    {
                        item.HashCpf = null;
                        item.MatchedRefundRecordId = null;
                        item.CheckoutAuditEventId = null;
                        item.ProvisionedTenantId = null;
                        item.UpdatedAtUtc = now;
                    }
                },
                onBatchFailed: (batchNum, ex) =>
                {
                    failedBatches++;
                    failures.Add($"{nameof(BlockedPurchase)}#batch{batchNum}:{ex.GetType().Name}");
                },
                cancellationToken);

            var removedReservations = await ProcessEntityBatchesAsync(
                entityName: nameof(TrialQuotaReservation),
                batchSize: batchSize,
                maxBatches: maxBatches,
                selectBatchAsync: async (ct) =>
                {
                    return await _db.TrialQuotaReservations
                        .Where(r =>
                            (r.State != TrialReservationState.Reserved && r.ResolvedAtUtc != null && r.ResolvedAtUtc <= reservationCutoff) ||
                            (r.State == TrialReservationState.Reserved && r.ExpiresAtUtc <= reservationCutoff))
                        .OrderBy(r => r.ExpiresAtUtc)
                        .ThenBy(r => r.Id)
                        .Take(batchSize)
                        .ToListAsync(ct);
                },
                applyBatch: batch => _db.TrialQuotaReservations.RemoveRange(batch),
                onBatchFailed: (batchNum, ex) =>
                {
                    failedBatches++;
                    failures.Add($"{nameof(TrialQuotaReservation)}#batch{batchNum}:{ex.GetType().Name}");
                },
                cancellationToken);

            var removedOperationalLogs = 0;
            var removedNotifications = 0;
            var anonymizedExpiredStudents = 0;

            if (_lgpdRetentionOptions is not null)
            {
                var lgpd = _lgpdRetentionOptions.CurrentValue ?? new RetentionPolicyOptions();
                var lgpdBatchSize = Math.Max(1, lgpd.BatchSize);
                var lgpdMaxBatches = Math.Max(1, lgpd.MaxBatchesPerRun);

                var logsCutoff = now.AddDays(-Math.Max(1, lgpd.LogsRetentionDays));
                removedOperationalLogs = await ProcessEntityBatchesAsync(
                    entityName: "OperationalLog",
                    batchSize: lgpdBatchSize,
                    maxBatches: lgpdMaxBatches,
                    selectBatchAsync: async (ct) =>
                    {
                        return await _db.Logs
                            .Where(l =>
                                l.Source != CheckoutAuditTrailService.LogSource &&
                                l.CreatedAt <= logsCutoff)
                            .OrderBy(l => l.CreatedAt)
                            .ThenBy(l => l.ID)
                            .Take(lgpdBatchSize)
                            .ToListAsync(ct);
                    },
                    applyBatch: batch => _db.Logs.RemoveRange(batch),
                    onBatchFailed: (batchNum, ex) =>
                    {
                        failedBatches++;
                        failures.Add($"OperationalLog#batch{batchNum}:{ex.GetType().Name}");
                    },
                    cancellationToken);

                var notificationsCutoff = now.AddDays(-Math.Max(1, lgpd.NotificationsRetentionDays));
                removedNotifications = await ProcessEntityBatchesAsync(
                    entityName: nameof(Notification),
                    batchSize: lgpdBatchSize,
                    maxBatches: lgpdMaxBatches,
                    selectBatchAsync: async (ct) =>
                    {
                        return await _db.Notifications
                            .Where(n => n.CreatedAt <= notificationsCutoff)
                            .OrderBy(n => n.CreatedAt)
                            .ThenBy(n => n.ID)
                            .Take(lgpdBatchSize)
                            .ToListAsync(ct);
                    },
                    applyBatch: batch => _db.Notifications.RemoveRange(batch),
                    onBatchFailed: (batchNum, ex) =>
                    {
                        failedBatches++;
                        failures.Add($"{nameof(Notification)}#batch{batchNum}:{ex.GetType().Name}");
                    },
                    cancellationToken);

                if (lgpd.EnableStudentAutoAnonymization)
                {
                    var studentCutoff = now.AddDays(-Math.Max(1, lgpd.DeactivatedStudentRetentionDays));
                    anonymizedExpiredStudents = await ProcessEntityBatchesAsync(
                        entityName: "ExpiredStudentAnonymization",
                        batchSize: lgpdBatchSize,
                        maxBatches: lgpdMaxBatches,
                        selectBatchAsync: async (ct) =>
                        {
                            return await _db.Students
                                .IgnoreQueryFilters()
                                .Where(s =>
                                    !s.IsActive &&
                                    s.DeactivatedAt != null &&
                                    s.DeactivatedAt <= studentCutoff &&
                                    s.FullName != "Titular Anonimizado (LGPD)")
                                .OrderBy(s => s.DeactivatedAt)
                                .ThenBy(s => s.ID)
                                .Take(lgpdBatchSize)
                                .ToListAsync(ct);
                        },
                        applyBatch: batch =>
                        {
                            foreach (var s in batch)
                            {
                                s.FullName = "Titular Anonimizado (LGPD)";
                                s.CPF = null;
                                s.RG = null;
                                s.SUSCard = null;
                                s.Address = "Anonimizado";
                                s.NameOfPersonResponsible = "Anonimizado";
                                s.UpdatedAt = now;
                            }
                        },
                        onBatchFailed: (batchNum, ex) =>
                        {
                            failedBatches++;
                            failures.Add($"ExpiredStudentAnonymization#batch{batchNum}:{ex.GetType().Name}");
                        },
                        cancellationToken);
                }
            }

            var summary = new RetentionCleanupSummary(
                RemovedRefundRecords: removedRefunds,
                RemovedRefundSeriesAlerts: removedAlerts,
                RemovedBlockReleaseGrants: removedGrants,
                AnonymizedBlockedPurchases: anonymizedBlocked,
                RemovedTrialQuotaReservations: removedReservations,
                FailedBatches: failedBatches,
                HadFailures: failedBatches > 0,
                RemovedOperationalLogs: removedOperationalLogs,
                RemovedNotifications: removedNotifications,
                AnonymizedExpiredStudents: anonymizedExpiredStudents);

            await RecordCleanupDiagnosticAsync(summary, failures, cancellationToken);
            return summary;
        }

        private async Task<int> ProcessEntityBatchesAsync<TEntity>(
            string entityName,
            int batchSize,
            int maxBatches,
            Func<CancellationToken, Task<List<TEntity>>> selectBatchAsync,
            Action<List<TEntity>> applyBatch,
            Action<int, Exception> onBatchFailed,
            CancellationToken cancellationToken)
            where TEntity : class
        {
            var totalProcessed = 0;

            for (var batchNum = 1; batchNum <= maxBatches; batchNum++)
            {
                List<TEntity> batch;
                try
                {
                    batch = await selectBatchAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        ex,
                        "RetentionCleanupJob: falha ao consultar lote {BatchNum} de {EntityName}.",
                        batchNum, entityName);
                    onBatchFailed(batchNum, ex);
                    break;
                }

                if (batch.Count == 0)
                {
                    break;
                }

                IDbContextTransaction? tx = null;
                try
                {
                    if (_db.Database.IsRelational())
                    {
                        tx = await _db.Database.BeginTransactionAsync(cancellationToken);
                    }

                    applyBatch(batch);

                    OnBeforeBatchCommitForTesting?.Invoke(entityName, batchNum);

                    await _db.SaveChangesAsync(cancellationToken);

                    if (tx is not null)
                    {
                        await tx.CommitAsync(cancellationToken);
                    }

                    totalProcessed += batch.Count;
                    _db.ChangeTracker.Clear();

                    if (batch.Count < batchSize)
                    {
                        break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (tx is not null)
                    {
                        try
                        {
                            await tx.RollbackAsync(CancellationToken.None);
                        }
                        catch
                        {
                            // Ignora erro secundário de rollback
                        }
                    }

                    _db.ChangeTracker.Clear();

                    _logger.LogWarning(
                        ex,
                        "RetentionCleanupJob: falha no lote {BatchNum} de {EntityName} ({ExceptionType}). Lotes restantes permanecem intactos para a próxima execução.",
                        batchNum, entityName, ex.GetType().Name);

                    onBatchFailed(batchNum, ex);
                    // Interrompe este tipo de entidade para evitar loop infinito sobre o mesmo lote falho;
                    // demais tipos de entidade continuam normalmente (Req 13.8).
                    break;
                }
                finally
                {
                    if (tx is not null)
                    {
                        await tx.DisposeAsync();
                    }
                }
            }

            return totalProcessed;
        }

        private async Task RecordCleanupDiagnosticAsync(
            RetentionCleanupSummary summary,
            List<string> failures,
            CancellationToken cancellationToken)
        {
            var status = summary.HadFailures ? "partial_failure" : "success";
            var detailsJson = JsonSerializer.Serialize(new
            {
                removedRefundRecords = summary.RemovedRefundRecords,
                removedRefundSeriesAlerts = summary.RemovedRefundSeriesAlerts,
                removedBlockReleaseGrants = summary.RemovedBlockReleaseGrants,
                anonymizedBlockedPurchases = summary.AnonymizedBlockedPurchases,
                removedTrialQuotaReservations = summary.RemovedTrialQuotaReservations,
                failedBatches = summary.FailedBatches,
                failures
            });

            var message =
                $"Limpeza de retenção concluída ({status}): RefundRecord={summary.RemovedRefundRecords}, " +
                $"RefundSeriesAlert={summary.RemovedRefundSeriesAlerts}, BlockReleaseGrant={summary.RemovedBlockReleaseGrants}, " +
                $"BlockedPurchase(anon)={summary.AnonymizedBlockedPurchases}, TrialQuotaReservation={summary.RemovedTrialQuotaReservations}.";

            _logger.LogInformation("{Message}", message);

            if (_auditTrail is not null)
            {
                try
                {
                    await _auditTrail.RecordDiagnosticAsync(
                        category: CategoryRetentionCleanup,
                        externalOrderId: "retention-cleanup",
                        auditEventId: null,
                        action: "cleanup",
                        status: status,
                        message: message,
                        logLevel: summary.HadFailures ? "Warning" : "Info",
                        detailsJson: detailsJson,
                        cancellationToken: cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "RetentionCleanupJob: falha ao gravar diagnóstico de limpeza.");
                }
            }
        }
    }

    public static class RetentionCleanupJobServiceCollectionExtensions
    {
        public static IServiceCollection AddRetentionCleanupJob(this IServiceCollection services)
        {
            services.AddScoped<IRetentionCleanupJob, RetentionCleanupJob>();
            return services;
        }
    }
}
