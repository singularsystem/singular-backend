using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services.Antifraud
{
    public enum ReprocessOutcome
    {
        Provisioned = 1,
        AlreadyProvisioned = 2,
        RefundedConflict = 3,
        Failed = 4
    }

    public sealed record ReprocessResult(
        ReprocessOutcome Outcome,
        string ExternalOrderId,
        string? ProvisionedTenantId = null,
        string? ErrorDiagnostic = null);

    public interface IBlockedPurchaseReprocessor
    {
        /// <summary>
        /// Provisiona a conta de UMA <see cref="BlockedPurchase"/> por caminho paralelo que não depende de
        /// <see cref="ProcessedCheckoutEvent"/> e não consulta o Bloqueio_Recompra (Req 9.8, 9.9, 9.10, Property 33).
        /// Idempotente e seguro sob concorrência via token de concorrência.
        /// </summary>
        Task<ReprocessResult> ReprocessAsync(
            Guid blockedPurchaseId,
            string? adminUserId = null,
            CancellationToken cancellationToken = default);
    }

    public sealed class BlockedPurchaseReprocessor : IBlockedPurchaseReprocessor
    {
        public const string CategoryBlockReleaseReprocessFailure = "CategoryBlockReleaseReprocessFailure";
        public const string PayloadUnavailableMessage = "payload original indisponível";

        private readonly AppDbContext _db;
        private readonly ICheckoutAuditTrailService _auditTrail;
        private readonly ICheckoutGatewayAdapterSelector _adapterSelector;
        private readonly IProvisioningService _provisioningService;
        private readonly ILogger<BlockedPurchaseReprocessor> _logger;
        private readonly TimeProvider _timeProvider;

        /// <summary>
        /// Hooks opcionais para testes injetarem falhas em pontos arbitrários do reprocessamento (Property 33).
        /// </summary>
        internal Action<BlockedPurchase>? OnBeforeProvisionForTesting { get; set; }
        internal Action<BlockedPurchase>? OnBeforeCommitForTesting { get; set; }

        public BlockedPurchaseReprocessor(
            AppDbContext db,
            ICheckoutAuditTrailService auditTrail,
            ICheckoutGatewayAdapterSelector adapterSelector,
            IProvisioningService provisioningService,
            ILogger<BlockedPurchaseReprocessor>? logger = null,
            TimeProvider? timeProvider = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _auditTrail = auditTrail ?? throw new ArgumentNullException(nameof(auditTrail));
            _adapterSelector = adapterSelector ?? throw new ArgumentNullException(nameof(adapterSelector));
            _provisioningService = provisioningService ?? throw new ArgumentNullException(nameof(provisioningService));
            _logger = logger ?? NullLogger<BlockedPurchaseReprocessor>.Instance;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public async Task<ReprocessResult> ReprocessAsync(
            Guid blockedPurchaseId,
            string? adminUserId = null,
            CancellationToken cancellationToken = default)
        {
            CheckoutEvent? committedEvent = null;
            Guid? committedAuditEventId = null;
            ProvisioningTransactionResult? committedProvisioning = null;
            string? observedOrderId = null;

            var strategy = _db.Database.CreateExecutionStrategy();
            var result = await strategy.ExecuteAsync(async () =>
            {
                IDbContextTransaction? tx = null;
                try
                {
                    if (_db.Database.IsRelational())
                    {
                        tx = await _db.Database.BeginTransactionAsync(cancellationToken);
                    }

                    var blocked = await _db.BlockedPurchases
                        .FirstOrDefaultAsync(b => b.Id == blockedPurchaseId, cancellationToken);

                    if (blocked is null)
                    {
                        await RollbackQuietlyAsync(tx);
                        return new ReprocessResult(ReprocessOutcome.Failed, string.Empty, ErrorDiagnostic: "Compra bloqueada não encontrada.");
                    }

                    observedOrderId = blocked.ExternalOrderId;

                    if (blocked.ProvisionedAtUtc.HasValue)
                    {
                        await RollbackQuietlyAsync(tx);
                        return new ReprocessResult(
                            ReprocessOutcome.AlreadyProvisioned,
                            blocked.ExternalOrderId,
                            blocked.ProvisionedTenantId);
                    }

                    if (blocked.RefundedAtUtc.HasValue)
                    {
                        await RollbackQuietlyAsync(tx);
                        return new ReprocessResult(
                            ReprocessOutcome.RefundedConflict,
                            blocked.ExternalOrderId,
                            ErrorDiagnostic: "A conta não pode ser criada para uma compra reembolsada.");
                    }

                    // Recupera payload original pelo caminho interno (NUNCA gera CategoryAuditPiiReveal)
                    CheckoutAuditEvent? auditEvent = null;
                    if (blocked.CheckoutAuditEventId.HasValue)
                    {
                        auditEvent = await _db.CheckoutAuditEvents
                            .AsNoTracking()
                            .FirstOrDefaultAsync(e => e.Id == blocked.CheckoutAuditEventId.Value, cancellationToken);
                    }

                    if (auditEvent is null)
                    {
                        await RollbackQuietlyAsync(tx);
                        await RecordFailureDiagnosticAsync(
                            blocked.ExternalOrderId,
                            blocked.CheckoutAuditEventId,
                            PayloadUnavailableMessage,
                            "PayloadUnavailable",
                            cancellationToken);

                        return new ReprocessResult(
                            ReprocessOutcome.Failed,
                            blocked.ExternalOrderId,
                            ErrorDiagnostic: PayloadUnavailableMessage);
                    }

                    var adapter = _adapterSelector.TryResolve(auditEvent.Gateway);
                    if (adapter is null)
                    {
                        await RollbackQuietlyAsync(tx);
                        await _auditTrail.RecordDiagnosticAsync(
                            category: CategoryBlockReleaseReprocessFailure,
                            externalOrderId: blocked.ExternalOrderId,
                            auditEventId: auditEvent.Id,
                            action: "ReprocessBlockedPurchase",
                            status: "unknown_gateway",
                            message: $"Gateway desconhecido '{auditEvent.Gateway}' sem adapter registrado; reprocessamento abortado sem efeitos.",
                            logLevel: "Warning",
                            cancellationToken: cancellationToken);

                        return new ReprocessResult(
                            ReprocessOutcome.Failed,
                            blocked.ExternalOrderId,
                            ErrorDiagnostic: "unknown_gateway");
                    }

                    CheckoutEvent checkoutEvent;
                    try
                    {
                        var rawBody = _auditTrail.DecryptPayloadForInternalProcessing(auditEvent);
                        checkoutEvent = adapter.Parse(rawBody);
                    }
                    catch (Exception ex)
                    {
                        await RollbackQuietlyAsync(tx);
                        await RecordFailureDiagnosticAsync(
                            blocked.ExternalOrderId,
                            auditEvent.Id,
                            $"{PayloadUnavailableMessage} ({ex.GetType().Name})",
                            ex.GetType().Name,
                            cancellationToken);

                        return new ReprocessResult(
                            ReprocessOutcome.Failed,
                            blocked.ExternalOrderId,
                            ErrorDiagnostic: PayloadUnavailableMessage);
                    }

                    OnBeforeProvisionForTesting?.Invoke(blocked);

                    var provResult = await _provisioningService.ProvisionBlockedPurchaseInTransactionAsync(
                        checkoutEvent,
                        cancellationToken);

                    var now = _timeProvider.GetUtcNow().UtcDateTime;
                    blocked.ProvisionedAtUtc = now;
                    blocked.ProvisionedTenantId = provResult.TenantId;
                    blocked.ProvisionedByAdminUserId = string.IsNullOrWhiteSpace(adminUserId) ? null : adminUserId.Trim();
                    blocked.UpdatedAtUtc = now;

                    OnBeforeCommitForTesting?.Invoke(blocked);

                    await _db.SaveChangesAsync(cancellationToken);

                    if (tx is not null)
                    {
                        await tx.CommitAsync(cancellationToken);
                    }

                    committedEvent = checkoutEvent;
                    committedAuditEventId = auditEvent.Id;
                    committedProvisioning = provResult;

                    return new ReprocessResult(
                        ReprocessOutcome.Provisioned,
                        blocked.ExternalOrderId,
                        provResult.TenantId);
                }
                catch (DbUpdateConcurrencyException)
                {
                    await RollbackQuietlyAsync(tx);
                    _db.ChangeTracker.Clear();

                    var reloaded = await _db.BlockedPurchases
                        .AsNoTracking()
                        .FirstOrDefaultAsync(b => b.Id == blockedPurchaseId, cancellationToken);

                    if (reloaded?.ProvisionedAtUtc.HasValue == true)
                    {
                        return new ReprocessResult(
                            ReprocessOutcome.AlreadyProvisioned,
                            reloaded.ExternalOrderId,
                            reloaded.ProvisionedTenantId);
                    }

                    if (reloaded?.RefundedAtUtc.HasValue == true)
                    {
                        return new ReprocessResult(
                            ReprocessOutcome.RefundedConflict,
                            reloaded.ExternalOrderId,
                            ErrorDiagnostic: "A conta não pode ser criada para uma compra reembolsada.");
                    }

                    var orderId = reloaded?.ExternalOrderId ?? observedOrderId ?? "unknown";
                    await RecordFailureDiagnosticAsync(
                        orderId,
                        reloaded?.CheckoutAuditEventId,
                        "Conflito de concorrência durante reprocessamento de compra bloqueada.",
                        nameof(DbUpdateConcurrencyException),
                        cancellationToken);

                    return new ReprocessResult(
                        ReprocessOutcome.Failed,
                        orderId,
                        ErrorDiagnostic: "Conflito de concorrência ao reprocessar compra bloqueada.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await RollbackQuietlyAsync(tx);
                    _db.ChangeTracker.Clear();

                    var orderId = observedOrderId ?? "unknown";
                    _logger.LogError(
                        ex,
                        "BlockedPurchaseReprocessor: falha ao reprocessar BlockedPurchaseId={BlockedId}, ExternalOrderId={OrderId}. Transação revertida.",
                        blockedPurchaseId, orderId);

                    await RecordFailureDiagnosticAsync(
                        orderId,
                        null,
                        $"Falha ao reprocessar compra bloqueada ({ex.GetType().Name}).",
                        ex.GetType().Name,
                        cancellationToken);

                    return new ReprocessResult(
                        ReprocessOutcome.Failed,
                        orderId,
                        ErrorDiagnostic: $"Falha ao reprocessar compra bloqueada ({ex.GetType().Name}).");
                }
                finally
                {
                    if (tx is not null)
                    {
                        await tx.DisposeAsync();
                    }
                }
            });

            // Pós-commit: enfileira e-mail de primeiro acesso (dedup existente por (Gateway, ExternalOrderId, EmailType))
            if (result.Outcome == ReprocessOutcome.Provisioned &&
                committedEvent is not null &&
                committedAuditEventId.HasValue &&
                committedProvisioning is not null)
            {
                try
                {
                    await _provisioningService.ExecutePostCommitActionsAsync(
                        committedEvent,
                        committedAuditEventId.Value,
                        committedProvisioning,
                        cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        ex,
                        "BlockedPurchaseReprocessor: conta provisionada para ExternalOrderId={OrderId}, mas houve falha ao enfileirar e-mail pós-commit.",
                        committedEvent.ExternalOrderId);
                }
            }

            return result;
        }

        private static async Task RollbackQuietlyAsync(IDbContextTransaction? tx)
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
        }

        private async Task RecordFailureDiagnosticAsync(
            string externalOrderId,
            Guid? auditEventId,
            string message,
            string exceptionType,
            CancellationToken cancellationToken)
        {
            try
            {
                await _auditTrail.RecordDiagnosticAsync(
                    category: CategoryBlockReleaseReprocessFailure,
                    externalOrderId: externalOrderId,
                    auditEventId: auditEventId,
                    action: "ReprocessBlockedPurchase",
                    status: "failed",
                    message: message,
                    logLevel: "Error",
                    detailsJson: $"{{\"externalOrderId\":\"{externalOrderId}\",\"exceptionType\":\"{exceptionType}\"}}",
                    cancellationToken: cancellationToken);
            }
            catch
            {
                // Nunca mascarar resultado do reprocessamento
            }
        }
    }

    public static class BlockedPurchaseReprocessorServiceCollectionExtensions
    {
        public static IServiceCollection AddBlockedPurchaseReprocessor(this IServiceCollection services)
        {
            services.AddScoped<IBlockedPurchaseReprocessor, BlockedPurchaseReprocessor>();
            return services;
        }
    }
}
