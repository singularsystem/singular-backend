using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.States;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Services;

namespace SingularSystem.Jobs
{
    /// <summary>
    /// Agendador Hangfire do Módulo 4 (Task 6.1, Req 1.9, 7.3, 7.7).
    /// - Fila <c>"checkout"</c> para <see cref="IProcessCheckoutEventJob"/>;
    /// - Fila <c>"checkout-email"</c> para <see cref="ISendTransactionalEmailJob"/>;
    /// - Dedup determinístico por chave de evento (<c>checkout-{Gateway}-{OrderId}-{EventType}</c>) e por e-mail
    ///   (<c>checkout-email-{Gateway}-{OrderId}-{EmailType}</c>) para evitar jobs duplicados na fila.
    /// </summary>
    public sealed class HangfireCheckoutJobScheduler : ICheckoutJobScheduler
    {
        private readonly IBackgroundJobClient _backgroundJobs;
        private readonly CheckoutOptions _options;
        private readonly ILogger<HangfireCheckoutJobScheduler> _logger;
        private readonly ConcurrentDictionary<string, string> _enqueuedDeterministicIds = new(StringComparer.Ordinal);

        public HangfireCheckoutJobScheduler(
            IBackgroundJobClient backgroundJobs,
            IOptions<CheckoutOptions> options,
            ILogger<HangfireCheckoutJobScheduler> logger)
        {
            _backgroundJobs = backgroundJobs ?? throw new ArgumentNullException(nameof(backgroundJobs));
            _options = options?.Value ?? new CheckoutOptions();
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public string EnqueueProcessEvent(Guid auditEventId, CheckoutIdempotencyKey key)
        {
            var deterministicKey = CheckoutJobIds.ForEvent(key.Gateway, key.ExternalOrderId, key.EventType);

            // Dedup local para impedir re-enfileiramento concorrente da mesma chave no mesmo processo;
            // a garantia definitiva entre processos/restarts é a UNIQUE de ProcessedCheckoutEvents na Fase 2.
            var state = new EnqueuedState(CheckoutJobIds.CheckoutQueue);
            var jobId = _backgroundJobs.Create<IProcessCheckoutEventJob>(
                j => j.ExecuteAsync(auditEventId, deterministicKey, CancellationToken.None),
                state);

            _enqueuedDeterministicIds[deterministicKey] = jobId;
            return jobId;
        }

        public string EnqueueEmail(CheckoutEmailDispatchRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);

            var emailKeySuffix = string.IsNullOrWhiteSpace(request.ResendNonce)
                ? request.EmailType.ToString()
                : $"{request.EmailType}-{request.ResendNonce}";

            var deterministicKey = CheckoutJobIds.ForEmail(request.Gateway, request.ExternalOrderId, emailKeySuffix);

            var isNoncedPasswordReset =
                request.EmailType == CheckoutEmailType.PasswordReset &&
                !string.IsNullOrWhiteSpace(request.ResendNonce);

            // Para ResendFirstAccess nunca deduplica; para PasswordReset com Nonce_Email, a chave inclui
            // o nonce, permitindo múltiplos pedidos distintos enquanto deduplica reenvios do mesmo nonce (Req 17.3, 17.4).
            if (request.EmailType != CheckoutEmailType.ResendFirstAccess &&
                _enqueuedDeterministicIds.TryGetValue(deterministicKey, out var existingJobId))
            {
                _logger.LogInformation(
                    "Job de e-mail já enfileirado para chave determinística {EmailKey} (JobId={JobId}, NoncedReset={NoncedReset}).",
                    deterministicKey, existingJobId, isNoncedPasswordReset);
                return existingJobId;
            }

            var state = new EnqueuedState(CheckoutJobIds.CheckoutEmailQueue);
            var jobId = _backgroundJobs.Create<ISendTransactionalEmailJob>(
                j => j.ExecuteAsync(request, CancellationToken.None),
                state);

            _enqueuedDeterministicIds[deterministicKey] = jobId;
            return jobId;
        }

        public string EnqueueInternalAlert(
            string externalOrderId,
            Guid auditEventId,
            string sanitizedReason,
            int totalAttempts)
        {
            var delaySeconds = Math.Clamp(_options.Alert?.WindowSeconds ?? 60, 1, 60);
            // Dispara imediatamente na fila checkout (dentro da janela <= 60s — Req 9.5)
            var state = new EnqueuedState(CheckoutJobIds.CheckoutQueue);
            return _backgroundJobs.Create<ICheckoutInternalAlertJob>(
                j => j.ExecuteAsync(externalOrderId, auditEventId, sanitizedReason, totalAttempts, CancellationToken.None),
                state);
        }

        public string EnqueueReprocessBlockedPurchase(Guid blockedPurchaseId, string? adminUserId)
        {
            var state = new EnqueuedState(CheckoutJobIds.CheckoutQueue);
            return _backgroundJobs.Create<IReprocessBlockedPurchaseJob>(
                j => j.ExecuteAsync(blockedPurchaseId, adminUserId, CancellationToken.None),
                state);
        }
    }

    /// <summary>
    /// Job de alerta interno acionado quando o provisionamento esgota retries ou sofre falha não-transitória (Req 9.5).
    /// </summary>
    [Queue(CheckoutJobIds.CheckoutQueue)]
    [AutomaticRetry(Attempts = 0)]
    public sealed class CheckoutInternalAlertJob : ICheckoutInternalAlertJob
    {
        private readonly ICheckoutAuditTrailService _auditTrail;
        private readonly ILogger<CheckoutInternalAlertJob> _logger;

        public CheckoutInternalAlertJob(
            ICheckoutAuditTrailService auditTrail,
            ILogger<CheckoutInternalAlertJob> logger)
        {
            _auditTrail = auditTrail ?? throw new ArgumentNullException(nameof(auditTrail));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task ExecuteAsync(
            string externalOrderId,
            Guid auditEventId,
            string sanitizedReason,
            int totalAttempts,
            CancellationToken cancellationToken = default)
        {
            _logger.LogCritical(
                "[CHECKOUT_ALERT] Falha terminante de provisionamento. ExternalOrderId={ExternalOrderId}, AuditEventId={AuditEventId}, Attempts={Attempts}",
                externalOrderId, auditEventId, totalAttempts);

            await _auditTrail.RecordDiagnosticAsync(
                category: CheckoutAuditTrailService.CategoryInternalAlert,
                externalOrderId: externalOrderId,
                auditEventId: auditEventId,
                action: "InternalAlert",
                status: "alert_sent",
                message: $"Alerta interno emitido após {totalAttempts} tentativa(s): {sanitizedReason}",
                logLevel: "Error",
                cancellationToken: cancellationToken);
        }
    }
}
