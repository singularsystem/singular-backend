using System;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;
using SingularSystem.Services.Antifraud;

namespace SingularSystem.Jobs
{
    /// <summary>
    /// Job Hangfire de Fase 2 (fila <c>"checkout"</c>, Task 6.1–6.2):
    /// Executa em UMA transação atômica: <c>INSERT ProcessedCheckoutEvent</c> + efeito de negócio completo
    /// (provisionamento Fluxo 1/2, bloqueio de recompra, suspensão/reembolso ou renovação).
    /// Violação UNIQUE (SQL Server 2601/2627 ou SQLite 19/2067) → reconhece já-processado e sai sem duplicar (Req 3.7, 4.8).
    /// Falha não-transitória → rollback + falha terminante + alerta interno ≤ 60s, ZERO retry (Req 9.3, 9.5).
    /// Falha transitória → rollback + relança exceção para retry Hangfire (default 3 × 60s — Req 1.9, 9.2).
    /// </summary>
    [Queue(CheckoutJobIds.CheckoutQueue)]
    [AutomaticRetry(Attempts = 3, DelaysInSeconds = new[] { 60, 60, 60 })]
    public sealed class ProcessCheckoutEventJob : IProcessCheckoutEventJob
    {
        public const string BlockedNoProvisioningMarker = "BlockedNoProvisioning";

        private readonly AppDbContext _db;
        private readonly ICheckoutGatewayAdapterSelector _adapterSelector;
        private readonly ICheckoutAuditTrailService _auditTrail;
        private readonly IProvisioningService _provisioningService;
        private readonly ISubscriptionTransitionService _transitionService;
        private readonly ICheckoutJobScheduler _jobScheduler;
        private readonly CheckoutOptions _options;
        private readonly ILogger<ProcessCheckoutEventJob> _logger;
        private readonly IHashCpfService? _hashCpfService;
        private readonly IPurchaseBlockService? _purchaseBlockService;
        private readonly IBlockedPurchaseReleaseHandler? _blockedReleaseHandler;
        private readonly IRefundRecordService? _refundRecordService;
        private readonly IRefundSeriesAlertService? _refundAlertService;
        private readonly SingularSystem.Domain.Privacy.IAutomatedDecisionNoticeService? _automatedDecisionNoticeService;

        /// <summary>
        /// Hook de teste opcional para injeção de falha controlada dentro da transação antes do commit (Property 6, 12).
        /// </summary>
        internal Func<CheckoutEvent, Task>? BeforeCommitTestHook { get; set; }

        public ProcessCheckoutEventJob(
            AppDbContext db,
            ICheckoutGatewayAdapterSelector adapterSelector,
            ICheckoutAuditTrailService auditTrail,
            IProvisioningService provisioningService,
            ISubscriptionTransitionService transitionService,
            ICheckoutJobScheduler jobScheduler,
            IOptions<CheckoutOptions> options,
            ILogger<ProcessCheckoutEventJob> logger,
            IHashCpfService? hashCpfService = null,
            IPurchaseBlockService? purchaseBlockService = null,
            IBlockedPurchaseReleaseHandler? blockedReleaseHandler = null,
            IRefundRecordService? refundRecordService = null,
            IRefundSeriesAlertService? refundAlertService = null,
            SingularSystem.Domain.Privacy.IAutomatedDecisionNoticeService? automatedDecisionNoticeService = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _adapterSelector = adapterSelector ?? throw new ArgumentNullException(nameof(adapterSelector));
            _auditTrail = auditTrail ?? throw new ArgumentNullException(nameof(auditTrail));
            _provisioningService = provisioningService ?? throw new ArgumentNullException(nameof(provisioningService));
            _transitionService = transitionService ?? throw new ArgumentNullException(nameof(transitionService));
            _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
            _options = options?.Value ?? new CheckoutOptions();
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _hashCpfService = hashCpfService;
            _purchaseBlockService = purchaseBlockService;
            _blockedReleaseHandler = blockedReleaseHandler;
            _refundRecordService = refundRecordService;
            _refundAlertService = refundAlertService;
            _automatedDecisionNoticeService = automatedDecisionNoticeService;
        }

        public Task ExecuteAsync(Guid auditEventId, string deterministicJobId, CancellationToken cancellationToken = default)
            => ExecuteWithAttemptTrackingAsync(auditEventId, deterministicJobId, currentAttempt: 1, maxAttempts: Math.Max(1, _options.Retry?.Attempts ?? 3), cancellationToken);

        public async Task ExecuteWithAttemptTrackingAsync(
            Guid auditEventId,
            string deterministicJobId,
            int currentAttempt,
            int maxAttempts,
            CancellationToken cancellationToken = default)
        {
            var auditEvent = await _db.CheckoutAuditEvents
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == auditEventId, cancellationToken);

            if (auditEvent is null)
            {
                _logger.LogWarning("ProcessCheckoutEventJob: AuditEventId={AuditEventId} não encontrado.", auditEventId);
                return;
            }

            var adapter = _adapterSelector.TryResolve(auditEvent.Gateway);
            if (adapter is null)
            {
                _logger.LogWarning(
                    "ProcessCheckoutEventJob: gateway desconhecido '{Gateway}' para AuditEventId={AuditEventId}. Nenhum efeito aplicado.",
                    auditEvent.Gateway, auditEvent.Id);

                await _auditTrail.RecordDiagnosticAsync(
                    category: CheckoutAuditTrailService.CategoryJobExecution,
                    externalOrderId: auditEvent.ExternalOrderId,
                    auditEventId: auditEvent.Id,
                    action: deterministicJobId,
                    status: "unknown_gateway",
                    message: $"Gateway desconhecido '{auditEvent.Gateway}' sem adapter registrado; nenhum efeito aplicado.",
                    logLevel: "Warning",
                    cancellationToken: cancellationToken);
                return;
            }

            byte[] rawBody;
            CheckoutEvent checkoutEvent;
            try
            {
                rawBody = _auditTrail.DecryptPayloadForInternalProcessing(auditEvent);
                checkoutEvent = adapter.Parse(rawBody);
            }
            catch (Exception ex)
            {
                var sanitized = CheckoutPiiMasker.SanitizeForLog(ex.Message);
                await RecordTerminalFailureAndAlertAsync(auditEvent.ExternalOrderId, auditEvent.Id, deterministicJobId, sanitized, currentAttempt, cancellationToken);
                return;
            }

            if (checkoutEvent.EventType == CheckoutEventType.Unknown)
            {
                await _auditTrail.RecordDiagnosticAsync(
                    category: CheckoutAuditTrailService.CategoryJobExecution,
                    externalOrderId: auditEvent.ExternalOrderId,
                    auditEventId: auditEvent.Id,
                    action: deterministicJobId,
                    status: "ignored_unknown",
                    message: "Evento desconhecido ignorado sem efeito de negócio.",
                    cancellationToken: cancellationToken);
                return;
            }

            var key = adapter.ExtractIdempotencyKey(checkoutEvent);

            // Pré-checagem de idempotência para providers sem enforcement de UNIQUE (ex.: EF InMemory em testes),
            // mantendo o banco relacional (SQL Server / SQLite) como juiz definitivo de concorrência via UNIQUE.
            var alreadyExists = await _db.ProcessedCheckoutEvents
                .AsNoTracking()
                .AnyAsync(
                    e => e.Gateway == key.Gateway
                      && e.ExternalOrderId == key.ExternalOrderId
                      && e.EventType == key.EventType,
                    cancellationToken);

            if (alreadyExists)
            {
                _logger.LogInformation(
                    "ProcessCheckoutEventJob: evento já processado ({Gateway}/{OrderId}/{EventType}). Saindo de forma idempotente.",
                    key.Gateway, key.ExternalOrderId, key.EventType);
                return;
            }

            var supportsTransactions = _db.Database.IsRelational();
            const int maxConcurrencyAttempts = 3;

            ProvisioningTransactionResult? provisioningResult = null;
            SubscriptionTransitionResult? transitionResult = null;
            PurchaseBlockDecision? blockDecision = null;
            RefundRecord? createdRefundRecord = null;
            var handledAsBlockedPurchase = false;
            var canceledWithoutImmediateSuspension = false;

            for (var concurrencyAttempt = 1; concurrencyAttempt <= maxConcurrencyAttempts; concurrencyAttempt++)
            {
                IDbContextTransaction? transaction = supportsTransactions
                    ? await _db.Database.BeginTransactionAsync(cancellationToken)
                    : null;

                provisioningResult = null;
                transitionResult = null;
                blockDecision = null;
                createdRefundRecord = null;
                handledAsBlockedPurchase = false;
                canceledWithoutImmediateSuspension = false;

                try
                {
                    var processedRow = new ProcessedCheckoutEvent
                    {
                        Id = Guid.NewGuid(),
                        Gateway = key.Gateway,
                        ExternalOrderId = key.ExternalOrderId,
                        EventType = key.EventType,
                        ProcessedAtUtc = DateTime.UtcNow,
                        HangfireJobId = deterministicJobId
                    };

                    _db.ProcessedCheckoutEvents.Add(processedRow);

                    switch (checkoutEvent.EventType)
                    {
                        case CheckoutEventType.OrderApproved:
                        case CheckoutEventType.SubscriptionTrialStarted:
                        {
                            var trimmedEmail = checkoutEvent.BuyerEmail?.Trim() ?? string.Empty;
                            var emailValid = ProvisioningService.IsValidEmailFormat(trimmedEmail);
                            ApplicationUser? existingUser = null;
                            if (emailValid)
                            {
                                var normalizedEmail = trimmedEmail.ToUpperInvariant();
                                // IgnoreQueryFilters: contas desativadas (IsActive=false) continuam no banco e ocupam o e-mail;
                                // a compra deve encontrá-las para reativá-las em vez de tentar criar um usuário duplicado.
                                existingUser = await _db.Users
                                    .IgnoreQueryFilters()
                                    .FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, cancellationToken);
                            }

                            // Req 8.1, 8.8: somente Fluxo 1 (usuário inexistente) passa pelo Bloqueio_Recompra;
                            // upgrade e reativação (existingUser != null) nunca são avaliados.
                            if (emailValid && existingUser is null && _purchaseBlockService is not null)
                            {
                                var hashCpf = _hashCpfService?.Compute(checkoutEvent.BuyerCpfRaw, checkoutEvent.ExternalOrderId).HashCpf;
                                blockDecision = await _purchaseBlockService.EvaluateAsync(
                                    checkoutEvent,
                                    hashCpf,
                                    auditEvent.Id,
                                    cancellationToken);

                                if (blockDecision.IsBlocked)
                                {
                                    processedRow.TenantId = null;
                                    processedRow.ProvisionedUserId = BlockedNoProvisioningMarker;
                                    break;
                                }
                            }

                            provisioningResult = await _provisioningService.ProvisionApprovedOrderInTransactionAsync(
                                checkoutEvent,
                                preResolvedExistingUser: existingUser,
                                userAlreadyResolved: emailValid,
                                cancellationToken: cancellationToken);
                            processedRow.TenantId = provisioningResult.TenantId;
                            processedRow.ProvisionedUserId = provisioningResult.UserId;
                            break;
                        }

                        case CheckoutEventType.OrderRefunded:
                        case CheckoutEventType.Chargeback:
                        {
                            // Desfecho 1 (Req 11.1–11.8): compra bloqueada pendente -> marcar devolvida, sem RefundRecord/alerta/suspensão/e-mail
                            if (_blockedReleaseHandler is not null)
                            {
                                var blockedRefund = await _blockedReleaseHandler.TryHandleBlockedPurchaseRefundAsync(
                                    checkoutEvent,
                                    auditEvent.Id,
                                    cancellationToken);
                                if (blockedRefund.HandledAsBlockedPurchase)
                                {
                                    handledAsBlockedPurchase = true;
                                    processedRow.TenantId = null;
                                    break;
                                }
                            }

                            transitionResult = await _transitionService.SuspendSubscriptionInTransactionAsync(
                                checkoutEvent,
                                cancellationToken);
                            processedRow.TenantId = transitionResult.TenantId;

                            if (transitionResult.SubscriptionMatched && !string.IsNullOrWhiteSpace(transitionResult.TenantId))
                            {
                                // Desfecho 2 (Req 4.1, 4.3, 4.5): pedido com Tenant -> RefundRecord na MESMA transação que a suspensão
                                if (_refundRecordService is not null)
                                {
                                    var origin = checkoutEvent.EventType == CheckoutEventType.Chargeback
                                        ? RefundOrigin.Chargeback
                                        : RefundOrigin.Reembolso;
                                    var hashCpf = _hashCpfService?.Compute(checkoutEvent.BuyerCpfRaw, checkoutEvent.ExternalOrderId).HashCpf;
                                    var emailDomain = BuyerIdentityNormalizer.ExtractEmailDomain(checkoutEvent.BuyerEmail);

                                    createdRefundRecord = await _refundRecordService.RecordAsync(
                                        checkoutEvent,
                                        transitionResult.TenantId,
                                        hashCpf,
                                        emailDomain,
                                        origin,
                                        cancellationToken);
                                }
                            }
                            else if (_blockedReleaseHandler is not null)
                            {
                                // Desfecho 3 (Req 11.9): sem BlockedPurchase e sem Tenant -> diagnóstico "pedido sem Tenant associado", sem erro e sem RefundRecord
                                await _blockedReleaseHandler.RecordOrphanRefundDiagnosticAsync(
                                    checkoutEvent,
                                    auditEvent.Id,
                                    cancellationToken);
                            }

                            break;
                        }

                        case CheckoutEventType.SubscriptionCanceled:
                        case CheckoutEventType.SubscriptionTrialCanceled:
                        {
                            // Req 4.6, 6.21, Property 20: na Greenn, SubscriptionCanceled/SubscriptionTrialCanceled só suspende
                            // imediatamente quando CurrentSaleStatus = refunded (sem usar oldStatus). Qualquer outro valor
                            // (inclusive nulo ou desconhecido) não altera a assinatura e apenas registra auditoria.
                            var isGreennCancel = string.Equals(
                                checkoutEvent.Gateway,
                                GreennGatewayAdapter.CanonicalGatewayName,
                                StringComparison.OrdinalIgnoreCase);

                            if (isGreennCancel &&
                                !string.Equals(checkoutEvent.CurrentSaleStatus?.Trim(), "refunded", StringComparison.OrdinalIgnoreCase))
                            {
                                canceledWithoutImmediateSuspension = true;
                                break;
                            }

                            transitionResult = await _transitionService.SuspendSubscriptionInTransactionAsync(
                                checkoutEvent,
                                cancellationToken);
                            processedRow.TenantId = transitionResult.TenantId;
                            break;
                        }

                        case CheckoutEventType.SubscriptionRenewed:
                            transitionResult = await _transitionService.RenewSubscriptionInTransactionAsync(
                                checkoutEvent,
                                cancellationToken);
                            processedRow.TenantId = transitionResult.TenantId;
                            break;

                        case CheckoutEventType.SubscriptionLate:
                            transitionResult = await _transitionService.MarkPastDueInTransactionAsync(
                                checkoutEvent,
                                cancellationToken);
                            processedRow.TenantId = transitionResult.TenantId;
                            break;
                    }

                    if (BeforeCommitTestHook is not null)
                    {
                        await BeforeCommitTestHook(checkoutEvent);
                    }

                    await _db.SaveChangesAsync(cancellationToken);

                    if (transaction is not null)
                    {
                        await transaction.CommitAsync(cancellationToken);
                    }

                    break;
                }
                catch (DbUpdateConcurrencyException concEx) when (concurrencyAttempt < maxConcurrencyAttempts)
                {
                    await RollbackAndClearTrackerAsync(transaction, cancellationToken);
                    _logger.LogWarning(
                        concEx,
                        "ProcessCheckoutEventJob: conflito de concorrência na tentativa {Attempt}/{MaxAttempts} para ExternalOrderId={OrderId}. Recarregando e reavaliando.",
                        concurrencyAttempt, maxConcurrencyAttempts, key.ExternalOrderId);
                    continue;
                }
                catch (DbUpdateException dbEx) when (IsUniqueConstraintViolation(dbEx))
                {
                    // Req 3.3, 3.7, 4.8: colisão de UNIQUE → evento já processado por corrida concorrente → rollback + saída limpa.
                    await RollbackAndClearTrackerAsync(transaction, cancellationToken);
                    _logger.LogInformation(
                        "ProcessCheckoutEventJob: colisão de UNIQUE para ({Gateway}/{OrderId}/{EventType}). Evento já processado.",
                        key.Gateway, key.ExternalOrderId, key.EventType);
                    return;
                }
                catch (CheckoutNonTransientException ntEx)
                {
                    // Req 9.3, 9.5, Property 23: falha não-transitória → rollback integral, ZERO retry, falha terminante + alerta interno ≤ 60s.
                    await RollbackAndClearTrackerAsync(transaction, cancellationToken);
                    var sanitized = CheckoutPiiMasker.SanitizeForLog($"{ntEx.FailureCode}: {ntEx.Message}");
                    await RecordTerminalFailureAndAlertAsync(key.ExternalOrderId, auditEvent.Id, deterministicJobId, sanitized, currentAttempt, cancellationToken);
                    return;
                }
                catch (Exception ex)
                {
                    // Req 1.9, 4.4, 9.2, 9.5: falha transitória → rollback integral + log + relança para retry Hangfire.
                    await RollbackAndClearTrackerAsync(transaction, cancellationToken);
                    var sanitized = CheckoutPiiMasker.SanitizeForLog(LogSanitizer.SanitizeException(ex));

                    _logger.LogError(
                        ex,
                        "ProcessCheckoutEventJob: falha transitória na tentativa {Attempt}/{MaxAttempts} para ExternalOrderId={OrderId}. Transação revertida.",
                        currentAttempt, maxAttempts, key.ExternalOrderId);

                    await _auditTrail.RecordDiagnosticAsync(
                        category: CheckoutAuditTrailService.CategoryJobExecution,
                        externalOrderId: key.ExternalOrderId,
                        auditEventId: auditEvent.Id,
                        action: deterministicJobId,
                        status: "retry_scheduled",
                        message: $"Tentativa {currentAttempt}/{maxAttempts} falhou e foi revertida ({ex.GetType().Name}).",
                        logLevel: "Warning",
                        detailsJson: sanitized,
                        cancellationToken: cancellationToken);

                    if (currentAttempt >= maxAttempts)
                    {
                        await RecordTerminalFailureAndAlertAsync(key.ExternalOrderId, auditEvent.Id, deterministicJobId, sanitized, currentAttempt, cancellationToken);
                    }

                    throw;
                }
                finally
                {
                    if (transaction is not null)
                    {
                        await transaction.DisposeAsync();
                    }
                }
            }

            // === PÓS-COMMIT (Req 4.2, 5.1, 5.2, 6.4, 6.6, 5.8, 14.1 — nunca executa se a transação reverteu!) ===
            var postCommitStatus = blockDecision is { IsBlocked: true }
                ? BlockedNoProvisioningMarker
                : handledAsBlockedPurchase
                    ? "blocked_purchase_refunded"
                    : canceledWithoutImmediateSuspension
                        ? "canceled_no_immediate_suspension"
                        : "completed";

            var postCommitMessage = blockDecision is { IsBlocked: true }
                ? $"Evento {key.EventType} concluído com {BlockedNoProvisioningMarker}."
                : canceledWithoutImmediateSuspension
                    ? $"Evento {key.EventType} da Greenn registrado em auditoria sem suspensão imediata (CurrentSaleStatus={checkoutEvent.CurrentSaleStatus ?? "ausente"})."
                    : $"Evento {key.EventType} processado com sucesso.";

            await _auditTrail.RecordDiagnosticAsync(
                category: CheckoutAuditTrailService.CategoryJobExecution,
                externalOrderId: key.ExternalOrderId,
                auditEventId: auditEvent.Id,
                action: deterministicJobId,
                status: postCommitStatus,
                message: postCommitMessage,
                cancellationToken: cancellationToken);

            if (blockDecision is { IsBlocked: true } && _purchaseBlockService is not null)
            {
                await _purchaseBlockService.EnqueueSupportAlertPostCommitAsync(
                    checkoutEvent,
                    blockDecision,
                    auditEvent.Id,
                    cancellationToken);

                if (_automatedDecisionNoticeService is not null)
                {
                    await _automatedDecisionNoticeService.NotifyBlockedPurchaseBuyerAsync(
                        checkoutEvent,
                        blockDecision,
                        auditEvent.Id,
                        cancellationToken);
                }

                return;
            }

            if (createdRefundRecord is not null && _refundAlertService is not null)
            {
                // Req 5.8: avaliação de alerta em série pós-commit; falha capturada e nunca reverte o reembolso
                await _refundAlertService.EvaluateAsync(createdRefundRecord, cancellationToken);
            }

            if ((checkoutEvent.EventType == CheckoutEventType.OrderApproved ||
                 checkoutEvent.EventType == CheckoutEventType.SubscriptionTrialStarted) && provisioningResult is not null)
            {
                await _provisioningService.ExecutePostCommitActionsAsync(
                    checkoutEvent,
                    auditEvent.Id,
                    provisioningResult,
                    cancellationToken);
            }
            else if (!handledAsBlockedPurchase &&
                     !canceledWithoutImmediateSuspension &&
                     (checkoutEvent.EventType == CheckoutEventType.OrderRefunded ||
                      checkoutEvent.EventType == CheckoutEventType.Chargeback ||
                      checkoutEvent.EventType == CheckoutEventType.SubscriptionCanceled ||
                      checkoutEvent.EventType == CheckoutEventType.SubscriptionTrialCanceled) &&
                     transitionResult is { SubscriptionMatched: true, StateChanged: true } &&
                     !string.IsNullOrWhiteSpace(transitionResult.RecipientEmail))
            {
                _jobScheduler.EnqueueEmail(new CheckoutEmailDispatchRequest(
                    Gateway: checkoutEvent.Gateway,
                    ExternalOrderId: checkoutEvent.ExternalOrderId,
                    EmailType: CheckoutEmailType.Suspension,
                    RecipientEmail: transitionResult.RecipientEmail!,
                    RecipientName: transitionResult.RecipientName,
                    PlanName: transitionResult.PlanName,
                    SuspensionReason: transitionResult.Reason ?? "Estorno ou cancelamento registrado pelo gateway de pagamento.",
                    AuditEventId: auditEvent.Id));
            }
        }

        private async Task RecordTerminalFailureAndAlertAsync(
            string externalOrderId,
            Guid auditEventId,
            string deterministicJobId,
            string sanitizedReason,
            int totalAttempts,
            CancellationToken cancellationToken)
        {
            await _auditTrail.RecordDiagnosticAsync(
                category: CheckoutAuditTrailService.CategoryJobTerminalFailure,
                externalOrderId: externalOrderId,
                auditEventId: auditEventId,
                action: deterministicJobId,
                status: "terminal_failure",
                message: $"Falha terminante após {totalAttempts} tentativa(s): {sanitizedReason}",
                logLevel: "Error",
                cancellationToken: cancellationToken);

            _jobScheduler.EnqueueInternalAlert(externalOrderId, auditEventId, sanitizedReason, totalAttempts);
        }

        private async Task RollbackAndClearTrackerAsync(IDbContextTransaction? transaction, CancellationToken cancellationToken)
        {
            if (transaction is not null)
            {
                try
                {
                    await transaction.RollbackAsync(cancellationToken);
                }
                catch
                {
                    // Ignora erro secundário de rollback se a conexão já foi abortada.
                }
            }

            _db.ChangeTracker.Clear();
        }

        /// <summary>
        /// Detecta violação de constraint UNIQUE no SQL Server (2601/2627) e SQLite (19 / UNIQUE constraint failed).
        /// </summary>
        public static bool IsUniqueConstraintViolation(DbUpdateException ex)
        {
            for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
            {
                if (cur is SqlException sqlEx && (sqlEx.Number == 2601 || sqlEx.Number == 2627))
                {
                    return true;
                }

                var msg = cur.Message;
                if (!string.IsNullOrEmpty(msg) &&
                    (msg.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase) ||
                     msg.Contains("duplicate key", StringComparison.OrdinalIgnoreCase) ||
                     msg.Contains("cannot insert duplicate", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
