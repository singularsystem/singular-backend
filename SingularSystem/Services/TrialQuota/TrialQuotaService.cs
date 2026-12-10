using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services.TrialQuota
{
    /// <summary>
    /// Serviço reutilizável de cota do Período_Inicial (7 dias a partir de FirstActivatedAt) em duas fases:
    /// ReserveAsync -> ConfirmAsync / ReleaseAsync (Req 1.1–1.23, Properties 2, 3, 4, 34, 35).
    /// Não altera CheckStudentQuotaAsync (Req 1.11).
    /// </summary>
    public sealed class TrialQuotaService : ITrialQuotaService
    {
        public const string CategoryQuotaReleaseFailure = "CheckoutQuotaReleaseFailure";
        public const string CategoryQuotaLateOverLimit = "CheckoutQuotaLateOverLimit";

        private readonly AppDbContext _db;
        private readonly ITrialWindowService _windowService;
        private readonly IOptionsMonitor<CheckoutOptions> _optionsMonitor;
        private readonly ICheckoutAuditTrailService? _auditTrail;
        private readonly ILogger<TrialQuotaService> _logger;
        private readonly TimeProvider _timeProvider;

        /// <summary>
        /// Hook de teste opcional para injetar falhas controladas em ReleaseAsync/ConfirmAsync (Property 34).
        /// </summary>
        internal Action<Guid>? OnBeforeReleaseSaveForTesting { get; set; }

        public TrialQuotaService(
            AppDbContext db,
            ITrialWindowService windowService,
            IOptionsMonitor<CheckoutOptions> optionsMonitor,
            ICheckoutAuditTrailService? auditTrail = null,
            ILogger<TrialQuotaService>? logger = null,
            TimeProvider? timeProvider = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _windowService = windowService ?? throw new ArgumentNullException(nameof(windowService));
            _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
            _auditTrail = auditTrail;
            _logger = logger ?? NullLogger<TrialQuotaService>.Instance;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public async Task<TrialQuotaReservationResult> ReserveAsync(
            string tenantId,
            TrialOperationType operationType,
            string? countingKey,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                return NotApplicableResult(operationType);
            }

            var trimmedTenantId = tenantId.Trim();
            var limit = TrialQuotaLimits.For(operationType);
            var now = _timeProvider.GetUtcNow().UtcDateTime;

            // 1. Resolve Período_Inicial via TrialWindowService (Req 1.6, 1.10, 1.16)
            var firstActivatedAt = await _windowService.GetOrBackfillFirstActivatedAtAsync(trimmedTenantId, cancellationToken);
            if (!firstActivatedAt.HasValue || !_windowService.IsWithinTrialWindow(firstActivatedAt.Value, now))
            {
                return NotApplicableResult(operationType);
            }

            var trialEndsAtUtc = firstActivatedAt.Value.Add(TrialWindowService.TrialDuration);

            string? keyHash = null;
            if (operationType == TrialOperationType.Pdf)
            {
                if (string.IsNullOrWhiteSpace(countingKey))
                {
                    throw new ArgumentException("countingKey é obrigatório para operações de PDF.", nameof(countingKey));
                }

                keyHash = CountingKeyBuilder.ComputeHash(countingKey);
            }

            var ttl = (_optionsMonitor.CurrentValue?.Quota ?? new CheckoutQuotaOptions()).GetEffectiveReservationTtl();
            var strategy = _db.Database.CreateExecutionStrategy();

            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                try
                {
                    // Serializa reservas concorrentes do mesmo Tenant e tipo via linha de contador (Req 1.8)
                    var counter = await LockOrCreateCounterAsync(trimmedTenantId, operationType, now, cancellationToken);

                    if (operationType == TrialOperationType.Pdf && keyHash is not null)
                    {
                        // 2. Chave PDF já confirmada -> AlreadyCounted mesmo se cota esgotada (Req 1.17)
                        var alreadyConfirmed = await _db.TrialQuotaCountedKeys
                            .AsNoTracking()
                            .AnyAsync(k => k.TenantId == trimmedTenantId && k.CountingKeyHash == keyHash, cancellationToken);

                        if (alreadyConfirmed)
                        {
                            var currentUsed = await ComputeUsedCountAsync(trimmedTenantId, operationType, counter.Count, now, cancellationToken);
                            await tx.CommitAsync(cancellationToken);
                            return new TrialQuotaReservationResult(
                                TrialReservationOutcome.AlreadyCounted,
                                ReservationId: null,
                                Limit: limit,
                                UsedCount: currentUsed,
                                TrialEndsAtUtc: trialEndsAtUtc,
                                ReservationExpiresAtUtc: null);
                        }

                        // 3. Reserva ativa existente para a mesma chave PDF -> reserva-irmã compartilhada (Req 1.8)
                        var hasActiveSibling = await _db.TrialQuotaReservations
                            .AsNoTracking()
                            .AnyAsync(r =>
                                r.TenantId == trimmedTenantId &&
                                r.OperationType == TrialOperationType.Pdf &&
                                r.CountingKeyHash == keyHash &&
                                r.State == TrialReservationState.Reserved &&
                                r.ExpiresAtUtc > now,
                                cancellationToken);

                        if (hasActiveSibling)
                        {
                            var sibling = new TrialQuotaReservation
                            {
                                Id = Guid.NewGuid(),
                                TenantId = trimmedTenantId,
                                OperationType = TrialOperationType.Pdf,
                                CountingKeyHash = keyHash,
                                State = TrialReservationState.Reserved,
                                ReservedAtUtc = now,
                                ExpiresAtUtc = now.Add(ttl)
                            };

                            _db.TrialQuotaReservations.Add(sibling);
                            await _db.SaveChangesAsync(cancellationToken);

                            var usedAfterSibling = await ComputeUsedCountAsync(trimmedTenantId, operationType, counter.Count, now, cancellationToken);
                            await tx.CommitAsync(cancellationToken);

                            return new TrialQuotaReservationResult(
                                TrialReservationOutcome.SharedWithActiveReservation,
                                ReservationId: sibling.Id,
                                Limit: limit,
                                UsedCount: usedAfterSibling,
                                TrialEndsAtUtc: trialEndsAtUtc,
                                ReservationExpiresAtUtc: sibling.ExpiresAtUtc);
                        }
                    }

                    // 4. Calcula UsedCount (confirmadas + reservas ativas em chaves distintas)
                    var usedCount = await ComputeUsedCountAsync(trimmedTenantId, operationType, counter.Count, now, cancellationToken);
                    if (usedCount >= limit)
                    {
                        await tx.CommitAsync(cancellationToken);
                        return new TrialQuotaReservationResult(
                            TrialReservationOutcome.Denied,
                            ReservationId: null,
                            Limit: limit,
                            UsedCount: usedCount,
                            TrialEndsAtUtc: trialEndsAtUtc,
                            ReservationExpiresAtUtc: null);
                    }

                    // 5. Insere reserva atômica sem alterar TrialQuotaCounter.Count (fase 1)
                    var reservation = new TrialQuotaReservation
                    {
                        Id = Guid.NewGuid(),
                        TenantId = trimmedTenantId,
                        OperationType = operationType,
                        CountingKeyHash = keyHash,
                        State = TrialReservationState.Reserved,
                        ReservedAtUtc = now,
                        ExpiresAtUtc = now.Add(ttl)
                    };

                    _db.TrialQuotaReservations.Add(reservation);
                    await _db.SaveChangesAsync(cancellationToken);
                    await tx.CommitAsync(cancellationToken);

                    return new TrialQuotaReservationResult(
                        TrialReservationOutcome.Reserved,
                        ReservationId: reservation.Id,
                        Limit: limit,
                        UsedCount: usedCount + 1,
                        TrialEndsAtUtc: trialEndsAtUtc,
                        ReservationExpiresAtUtc: reservation.ExpiresAtUtc);
                }
                catch
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    throw;
                }
            });
        }

        public async Task<TrialConfirmOutcome> ConfirmAsync(
            Guid reservationId,
            CancellationToken cancellationToken = default)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var strategy = _db.Database.CreateExecutionStrategy();

            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                try
                {
                    var reservation = await _db.TrialQuotaReservations
                        .FirstOrDefaultAsync(r => r.Id == reservationId, cancellationToken);

                    if (reservation is null)
                    {
                        await tx.CommitAsync(cancellationToken);
                        return TrialConfirmOutcome.NotFound;
                    }

                    if (reservation.State == TrialReservationState.Confirmed)
                    {
                        await tx.CommitAsync(cancellationToken);
                        return TrialConfirmOutcome.AlreadyConfirmed;
                    }

                    if (reservation.State == TrialReservationState.Released)
                    {
                        await tx.CommitAsync(cancellationToken);
                        return TrialConfirmOutcome.NotFound;
                    }

                    if (reservation.State == TrialReservationState.ExpiredNotConsumed)
                    {
                        await tx.CommitAsync(cancellationToken);
                        return TrialConfirmOutcome.NotConsumedLateOverLimit;
                    }

                    var limit = TrialQuotaLimits.For(reservation.OperationType);
                    var counter = await LockOrCreateCounterAsync(
                        reservation.TenantId,
                        reservation.OperationType,
                        now,
                        cancellationToken);

                    // PDF: se chave já confirmada (ex.: por reserva-irmã), marca confirmada sem incrementar Count
                    if (reservation.OperationType == TrialOperationType.Pdf &&
                        !string.IsNullOrEmpty(reservation.CountingKeyHash))
                    {
                        var keyExists = await _db.TrialQuotaCountedKeys
                            .AsNoTracking()
                            .AnyAsync(k =>
                                k.TenantId == reservation.TenantId &&
                                k.CountingKeyHash == reservation.CountingKeyHash,
                                cancellationToken);

                        if (keyExists)
                        {
                            reservation.State = TrialReservationState.Confirmed;
                            reservation.ResolvedAtUtc = now;
                            await _db.SaveChangesAsync(cancellationToken);
                            await tx.CommitAsync(cancellationToken);
                            return TrialConfirmOutcome.AlreadyConfirmed;
                        }
                    }

                    var isExpired = reservation.ExpiresAtUtc <= now;
                    if (isExpired)
                    {
                        // Req 1.23 / Property 35: confirmação tardia só consome se a cota ainda comporta
                        var activeOtherCount = await ComputeActiveReservationsExcludingAsync(
                            reservation.TenantId,
                            reservation.OperationType,
                            reservation.Id,
                            reservation.CountingKeyHash,
                            now,
                            cancellationToken);

                        if (counter.Count + activeOtherCount >= limit)
                        {
                            reservation.State = TrialReservationState.ExpiredNotConsumed;
                            reservation.ResolvedAtUtc = now;
                            await _db.SaveChangesAsync(cancellationToken);
                            await tx.CommitAsync(cancellationToken);

                            await TryRecordDiagnosticAsync(
                                CategoryQuotaLateOverLimit,
                                reservation.Id,
                                reservation.OperationType,
                                "late_over_limit",
                                $"Confirmação tardia não consumida (cota no limite): ReservationId={reservation.Id}, OperationType={reservation.OperationType}.",
                                "Warning");

                            return TrialConfirmOutcome.NotConsumedLateOverLimit;
                        }
                    }

                    if (reservation.OperationType == TrialOperationType.Pdf &&
                        !string.IsNullOrEmpty(reservation.CountingKeyHash))
                    {
                        _db.TrialQuotaCountedKeys.Add(new TrialQuotaCountedKey
                        {
                            Id = Guid.NewGuid(),
                            TenantId = reservation.TenantId,
                            CountingKeyHash = reservation.CountingKeyHash,
                            CreatedAt = now
                        });
                    }

                    counter.Count += 1;
                    counter.UpdatedAt = now;
                    reservation.State = TrialReservationState.Confirmed;
                    reservation.ResolvedAtUtc = now;

                    try
                    {
                        await _db.SaveChangesAsync(cancellationToken);
                        await tx.CommitAsync(cancellationToken);
                        return isExpired ? TrialConfirmOutcome.ConfirmedLate : TrialConfirmOutcome.Confirmed;
                    }
                    catch (DbUpdateException) when (reservation.OperationType == TrialOperationType.Pdf)
                    {
                        // Corrida de inserção de chave irmã -> trata como AlreadyConfirmed
                        await tx.RollbackAsync(CancellationToken.None);
                        _db.ChangeTracker.Clear();

                        var refreshed = await _db.TrialQuotaReservations
                            .FirstOrDefaultAsync(r => r.Id == reservationId, cancellationToken);
                        if (refreshed is not null && refreshed.State == TrialReservationState.Reserved)
                        {
                            refreshed.State = TrialReservationState.Confirmed;
                            refreshed.ResolvedAtUtc = now;
                            await _db.SaveChangesAsync(cancellationToken);
                        }
                        return TrialConfirmOutcome.AlreadyConfirmed;
                    }
                }
                catch
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    throw;
                }
            });
        }

        public async Task ReleaseAsync(
            Guid reservationId,
            CancellationToken cancellationToken = default)
        {
            TrialOperationType? observedOpType = null;
            try
            {
                var now = _timeProvider.GetUtcNow().UtcDateTime;
                var reservation = await _db.TrialQuotaReservations
                    .FirstOrDefaultAsync(r => r.Id == reservationId, cancellationToken);

                if (reservation is null)
                {
                    return;
                }

                observedOpType = reservation.OperationType;
                if (reservation.State != TrialReservationState.Reserved)
                {
                    return;
                }

                OnBeforeReleaseSaveForTesting?.Invoke(reservationId);

                reservation.State = TrialReservationState.Released;
                reservation.ResolvedAtUtc = now;
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                // Req 1.23: ReleaseAsync nunca lança; registra diagnóstico sem dado pessoal e reserva expira no TTL
                _logger.LogWarning(
                    "Falha ao devolver Reserva_Cota ReservationId={ReservationId} OperationType={OperationType} Exception={ExceptionType}.",
                    reservationId, observedOpType?.ToString() ?? "Unknown", ex.GetType().Name);

                await TryRecordDiagnosticAsync(
                    CategoryQuotaReleaseFailure,
                    reservationId,
                    observedOpType,
                    "release_failed",
                    $"Falha ao devolver reserva de cota: ReservationId={reservationId}, OperationType={observedOpType?.ToString() ?? "Unknown"}, Exception={ex.GetType().Name}.",
                    "Warning");
            }
        }

        private async Task<TrialQuotaCounter> LockOrCreateCounterAsync(
            string tenantId,
            TrialOperationType operationType,
            DateTime now,
            CancellationToken ct)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var affected = await _db.TrialQuotaCounters
                    .Where(c => c.TenantId == tenantId && c.OperationType == operationType)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.UpdatedAt, now), ct);

                if (affected > 0)
                {
                    var existing = await _db.TrialQuotaCounters
                        .FirstAsync(c => c.TenantId == tenantId && c.OperationType == operationType, ct);
                    await _db.Entry(existing).ReloadAsync(ct);
                    return existing;
                }

                var created = new TrialQuotaCounter
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    OperationType = operationType,
                    Count = 0,
                    UpdatedAt = now
                };

                _db.TrialQuotaCounters.Add(created);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return created;
                }
                catch (DbUpdateException)
                {
                    _db.Entry(created).State = EntityState.Detached;
                }
            }

            return await _db.TrialQuotaCounters
                .FirstAsync(c => c.TenantId == tenantId && c.OperationType == operationType, ct);
        }

        private async Task<int> ComputeUsedCountAsync(
            string tenantId,
            TrialOperationType operationType,
            int confirmedCount,
            DateTime now,
            CancellationToken ct)
        {
            if (operationType == TrialOperationType.Ia)
            {
                var activeIa = await _db.TrialQuotaReservations
                    .AsNoTracking()
                    .CountAsync(r =>
                        r.TenantId == tenantId &&
                        r.OperationType == TrialOperationType.Ia &&
                        r.State == TrialReservationState.Reserved &&
                        r.ExpiresAtUtc > now,
                        ct);

                return confirmedCount + activeIa;
            }

            // PDF: conta chaves distintas com ao menos uma reserva ativa (que ainda não estejam confirmadas)
            var activeKeys = await _db.TrialQuotaReservations
                .AsNoTracking()
                .Where(r =>
                    r.TenantId == tenantId &&
                    r.OperationType == TrialOperationType.Pdf &&
                    r.State == TrialReservationState.Reserved &&
                    r.ExpiresAtUtc > now &&
                    r.CountingKeyHash != null)
                .Select(r => r.CountingKeyHash!)
                .Distinct()
                .ToListAsync(ct);

            if (activeKeys.Count == 0)
            {
                return confirmedCount;
            }

            var confirmedKeys = await _db.TrialQuotaCountedKeys
                .AsNoTracking()
                .Where(k => k.TenantId == tenantId && activeKeys.Contains(k.CountingKeyHash))
                .Select(k => k.CountingKeyHash)
                .ToListAsync(ct);

            var confirmedSet = new HashSet<string>(confirmedKeys, StringComparer.Ordinal);
            var unconfirmedActiveDistinct = activeKeys.Count(k => !confirmedSet.Contains(k));
            return confirmedCount + unconfirmedActiveDistinct;
        }

        private async Task<int> ComputeActiveReservationsExcludingAsync(
            string tenantId,
            TrialOperationType operationType,
            Guid excludedReservationId,
            string? excludedKeyHash,
            DateTime now,
            CancellationToken ct)
        {
            if (operationType == TrialOperationType.Ia)
            {
                return await _db.TrialQuotaReservations
                    .AsNoTracking()
                    .CountAsync(r =>
                        r.TenantId == tenantId &&
                        r.OperationType == TrialOperationType.Ia &&
                        r.Id != excludedReservationId &&
                        r.State == TrialReservationState.Reserved &&
                        r.ExpiresAtUtc > now,
                        ct);
            }

            var otherKeys = await _db.TrialQuotaReservations
                .AsNoTracking()
                .Where(r =>
                    r.TenantId == tenantId &&
                    r.OperationType == TrialOperationType.Pdf &&
                    r.Id != excludedReservationId &&
                    r.State == TrialReservationState.Reserved &&
                    r.ExpiresAtUtc > now &&
                    r.CountingKeyHash != null &&
                    r.CountingKeyHash != excludedKeyHash)
                .Select(r => r.CountingKeyHash!)
                .Distinct()
                .ToListAsync(ct);

            if (otherKeys.Count == 0)
            {
                return 0;
            }

            var confirmedKeys = await _db.TrialQuotaCountedKeys
                .AsNoTracking()
                .Where(k => k.TenantId == tenantId && otherKeys.Contains(k.CountingKeyHash))
                .Select(k => k.CountingKeyHash)
                .ToListAsync(ct);

            var confirmedSet = new HashSet<string>(confirmedKeys, StringComparer.Ordinal);
            return otherKeys.Count(k => !confirmedSet.Contains(k));
        }

        private async Task TryRecordDiagnosticAsync(
            string category,
            Guid reservationId,
            TrialOperationType? operationType,
            string status,
            string message,
            string logLevel)
        {
            if (_auditTrail is null)
            {
                return;
            }

            try
            {
                await _auditTrail.RecordDiagnosticAsync(
                    category: category,
                    externalOrderId: $"quota-{reservationId:N}",
                    auditEventId: reservationId,
                    action: operationType?.ToString() ?? "Unknown",
                    status: status,
                    message: message,
                    logLevel: logLevel,
                    cancellationToken: CancellationToken.None);
            }
            catch
            {
                // Nunca mascarar exceção original nem lançar a partir de diagnóstico
            }
        }

        private static TrialQuotaReservationResult NotApplicableResult(TrialOperationType operationType) =>
            new(
                TrialReservationOutcome.NotApplicable,
                ReservationId: null,
                Limit: TrialQuotaLimits.For(operationType),
                UsedCount: 0,
                TrialEndsAtUtc: null,
                ReservationExpiresAtUtc: null);
    }

    public static class TrialQuotaServiceCollectionExtensions
    {
        public static IServiceCollection AddTrialQuotaService(this IServiceCollection services)
        {
            services.AddScoped<ITrialQuotaService, TrialQuotaService>();
            return services;
        }
    }
}
