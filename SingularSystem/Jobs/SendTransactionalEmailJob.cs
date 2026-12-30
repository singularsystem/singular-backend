using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;
using SingularSystem.Configuration;
using SingularSystem.Interfaces;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;

namespace SingularSystem.Jobs
{
    /// <summary>
    /// Job Hangfire de envio de e-mails transacionais do checkout (fila <c>"checkout-email"</c>, Task 10.1–10.2).
    /// - <c>[AutomaticRetry(Attempts = 0)]</c>: retry desabilitado no nível Hangfire para não duplicar camadas;
    ///   toda resiliência é gerenciada por política Polly exponencial interna (default 5 tentativas: 30s, 60s, 120s, 240s, 480s).
    /// - E-mail destinatário malformado → falha não-transitória imediata, ZERO retry (Req 9.3).
    /// - Dedup por chave <c>(Gateway, ExternalOrderId, EmailType)</c> (Req 5.3).
    /// - Esgotadas as tentativas → falha terminante registrada em log diagnóstico correlacionado por ExternalOrderId,
    ///   NUNCA reverte provisionamento commitado e NUNCA dispara alerta interno (Req 5.6, 6.5, 9.4).
    /// - Jamais registra o token de primeiro acesso em qualquer log (Req 10.5).
    /// </summary>
    [Queue(CheckoutJobIds.CheckoutEmailQueue)]
    [AutomaticRetry(Attempts = 0)]
    public sealed class SendTransactionalEmailJob : ISendTransactionalEmailJob
    {
        private readonly IEmailService _emailService;
        private readonly ICheckoutEmailService _templateService;
        private readonly ICheckoutAuditTrailService _auditTrail;
        private readonly AppDbContext _db;
        private readonly CheckoutOptions _options;
        private readonly ILogger<SendTransactionalEmailJob> _logger;
        private readonly TimeProvider _timeProvider;
        private readonly CheckoutPayloadProtector? _payloadProtector;

        public SendTransactionalEmailJob(
            IEmailService emailService,
            ICheckoutEmailService templateService,
            ICheckoutAuditTrailService auditTrail,
            AppDbContext db,
            IOptions<CheckoutOptions> options,
            ILogger<SendTransactionalEmailJob> logger,
            TimeProvider? timeProvider = null,
            CheckoutPayloadProtector? payloadProtector = null)
        {
            _emailService = emailService ?? throw new ArgumentNullException(nameof(emailService));
            _templateService = templateService ?? throw new ArgumentNullException(nameof(templateService));
            _auditTrail = auditTrail ?? throw new ArgumentNullException(nameof(auditTrail));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _options = options?.Value ?? new CheckoutOptions();
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _timeProvider = timeProvider ?? TimeProvider.System;
            _payloadProtector = payloadProtector;
        }

        /// <summary>
        /// Hook de teste opcional para capturar os intervalos de backoff exatos sem aguardar tempo real.
        /// </summary>
        internal Action<TimeSpan>? OnRetryDelayScheduled { get; set; }

        /// <summary>
        /// Quando true em testes com clock fake, pula a espera real após notificar <see cref="OnRetryDelayScheduled"/>.
        /// </summary>
        internal bool SkipRealDelayForTesting { get; set; }

        public async Task ExecuteAsync(CheckoutEmailDispatchRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);

            var isNoncedPasswordReset =
                request.EmailType == CheckoutEmailType.PasswordReset &&
                !string.IsNullOrWhiteSpace(request.ResendNonce);

            string dedupAction;
            if (isNoncedPasswordReset)
            {
                // Preserva o Nonce_Email na chave (sem truncamento de 50 chars) para permitir pedidos distintos
                // e ainda deduplicar reexecuções do mesmo job com o mesmo nonce (Req 17.3, 17.4).
                var rawComposite = $"{request.Gateway}|{request.ExternalOrderId}|{request.EmailType}|{request.ResendNonce!.Trim()}";
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawComposite)))[..32].ToLowerInvariant();
                dedupAction = $"pwreset-{hash}";
            }
            else
            {
                var dedupSuffix = string.IsNullOrWhiteSpace(request.ResendNonce)
                    ? request.EmailType.ToString()
                    : $"{request.EmailType}-{request.ResendNonce}";
                dedupAction = CheckoutJobIds.ForEmail(request.Gateway, request.ExternalOrderId, dedupSuffix);
                if (dedupAction.Length > 50)
                {
                    dedupAction = dedupAction[..50];
                }
            }

            // 1. Dedup de disparo de e-mail:
            // - ResendFirstAccess pula a checagem de dedup.
            // - PasswordReset com ResendNonce pula a dedup por (Gateway, ExternalOrderId, EmailType) e só deduplica o mesmo nonce.
            // - Demais tipos mantêm dedup por (Gateway, ExternalOrderId, EmailType).
            if (request.EmailType != CheckoutEmailType.ResendFirstAccess)
            {
                var alreadySent = await _db.Logs
                    .AsNoTracking()
                    .AnyAsync(
                        l => l.Source == CheckoutAuditTrailService.LogSource
                          && l.EntityType == CheckoutAuditTrailService.CategoryEmailDispatch
                          && l.Action == dedupAction
                          && l.Message.Contains("enviado com sucesso"),
                        cancellationToken);

                if (alreadySent)
                {
                    _logger.LogInformation(
                        "SendTransactionalEmailJob: e-mail {EmailType} já disparado para ExternalOrderId={OrderId}. Ignorando duplicata.",
                        request.EmailType, LogSanitizer.Sanitize(request.ExternalOrderId));
                    return;
                }
            }

            // 1.5. Req 14.9: Aviso_Suporte não deve ser enviado se a BlockedPurchase já foi marcada como devolvida
            if (request.EmailType == CheckoutEmailType.BlockedPurchaseSupportAlert &&
                !string.IsNullOrWhiteSpace(request.ExternalOrderId))
            {
                var blocked = await _db.BlockedPurchases
                    .AsNoTracking()
                    .FirstOrDefaultAsync(b => b.ExternalOrderId == request.ExternalOrderId.Trim(), cancellationToken);

                if (blocked is not null && blocked.RefundedAtUtc.HasValue)
                {
                    _logger.LogInformation(
                        "SendTransactionalEmailJob: Aviso_Suporte ignorado para ExternalOrderId={OrderId} porque a compra bloqueada já foi devolvida.",
                        LogSanitizer.Sanitize(request.ExternalOrderId));

                    await _auditTrail.RecordDiagnosticAsync(
                        category: CheckoutAuditTrailService.CategoryEmailDispatch,
                        externalOrderId: request.ExternalOrderId,
                        auditEventId: request.AuditEventId,
                        action: dedupAction,
                        status: "skipped_already_refunded",
                        message: "Aviso_Suporte ignorado porque a Compra_Bloqueada já está marcada como devolvida.",
                        logLevel: "Info",
                        cancellationToken: cancellationToken);
                    return;
                }
            }

            // 2. Validação sintática prévia do destinatário (Req 9.3 — malformado → não-transitória, zero retry)
            if (!ProvisioningService.IsValidEmailFormat(request.RecipientEmail))
            {
                await _auditTrail.RecordDiagnosticAsync(
                    category: CheckoutAuditTrailService.CategoryEmailTerminalFailure,
                    externalOrderId: request.ExternalOrderId,
                    auditEventId: request.AuditEventId,
                    action: dedupAction,
                    status: "terminal_failure_malformed_email",
                    message: $"Falha não-transitória: e-mail destinatário malformado para tipo {request.EmailType} (0 retries).",
                    logLevel: "Error",
                    cancellationToken: cancellationToken);
                return;
            }

            var effectiveRequest = request;
            if (!string.IsNullOrEmpty(request.FirstAccessToken) &&
                request.FirstAccessToken.StartsWith(CheckoutPayloadProtector.ProtectedTokenPrefix, StringComparison.Ordinal))
            {
                if (_payloadProtector is null)
                {
                    await _auditTrail.RecordDiagnosticAsync(
                        category: CheckoutAuditTrailService.CategoryEmailTerminalFailure,
                        externalOrderId: request.ExternalOrderId,
                        auditEventId: request.AuditEventId,
                        action: dedupAction,
                        status: "terminal_failure_missing_protector",
                        message: "Falha ao descriptografar token protegido: protetor indisponível.",
                        logLevel: "Error",
                        cancellationToken: cancellationToken);
                    return;
                }

                effectiveRequest = request with
                {
                    FirstAccessToken = _payloadProtector.UnprotectToken(request.FirstAccessToken)
                };
            }

            var rendered = _templateService.Render(effectiveRequest);

            // 3. Política Polly de retry exponencial (Req 9.1 / 6.5 / 14.5)
            // - E-mails padrão (Welcome/Upgrade/Reactivation/Resend): 5 retries: 30s, 60s, 120s, 240s, 480s (configurável via Checkout:EmailRetry)
            // - E-mail de suspensão (Req 6.5): 3 novas tentativas com intervalo de 60s
            // - Aviso_Suporte (Req 14.5): Checkout:SupportAlertRetry:Attempts (padrão 5) com backoff exponencial
            var isSuspension = request.EmailType == CheckoutEmailType.Suspension;
            var isSupportAlert = request.EmailType == CheckoutEmailType.BlockedPurchaseSupportAlert;
            var maxRetries = isSuspension
                ? 3
                : isSupportAlert
                    ? Math.Max(1, _options.SupportAlertRetry?.Attempts ?? 5)
                    : Math.Max(1, _options.EmailRetry?.MaxAttempts ?? 5);
            var initialDelaySec = isSuspension
                ? 60
                : Math.Max(1, _options.EmailRetry?.InitialDelaySeconds ?? 30);
            var maxDelaySec = isSuspension
                ? 60
                : Math.Max(initialDelaySec, _options.EmailRetry?.MaxDelaySeconds ?? 480);

            var attemptCounter = 0;

            var pipeline = new ResiliencePipelineBuilder
            {
                TimeProvider = _timeProvider
            }
            .AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = maxRetries,
                ShouldHandle = new PredicateBuilder().Handle<Exception>(ex => ex is not CheckoutNonTransientException and not OperationCanceledException),
                DelayGenerator = args =>
                {
                    var delaySeconds = isSuspension
                        ? 60.0
                        : Math.Min(maxDelaySec, initialDelaySec * Math.Pow(2, args.AttemptNumber));
                    var delay = TimeSpan.FromSeconds(delaySeconds);
                    OnRetryDelayScheduled?.Invoke(delay);
                    return ValueTask.FromResult<TimeSpan?>(SkipRealDelayForTesting ? TimeSpan.Zero : delay);
                },
                OnRetry = async args =>
                {
                    var sanitizedError = CheckoutPiiMasker.SanitizeForLog(
                        args.Outcome.Exception?.Message ?? "Erro transitório",
                        firstAccessToken: request.FirstAccessToken);

                    _logger.LogWarning(
                        "SendTransactionalEmailJob: tentativa {Attempt} falhou para ExternalOrderId={OrderId} ({EmailType}). Agendando retry.",
                        args.AttemptNumber + 1, request.ExternalOrderId, request.EmailType);

                    await _auditTrail.RecordDiagnosticAsync(
                        category: CheckoutAuditTrailService.CategoryEmailDispatch,
                        externalOrderId: request.ExternalOrderId,
                        auditEventId: request.AuditEventId,
                        action: dedupAction,
                        status: $"retry_{args.AttemptNumber + 1}",
                        message: $"Tentativa {args.AttemptNumber + 1} de e-mail {request.EmailType} falhou ({args.Outcome.Exception?.GetType().Name}).",
                        logLevel: "Warning",
                        detailsJson: sanitizedError,
                        cancellationToken: cancellationToken);
                }
            })
            .Build();

            try
            {
                await pipeline.ExecuteAsync(async ct =>
                {
                    attemptCounter++;
                    await _emailService.SendEmailAsync(
                        request.RecipientEmail,
                        rendered.Subject,
                        rendered.HtmlBody,
                        isHtml: true);
                }, cancellationToken);

                if (request.EmailType == CheckoutEmailType.BlockedPurchaseSupportAlert &&
                    !string.IsNullOrWhiteSpace(request.ExternalOrderId))
                {
                    var blockedEntity = await _db.BlockedPurchases
                        .FirstOrDefaultAsync(b => b.ExternalOrderId == request.ExternalOrderId.Trim(), cancellationToken);
                    if (blockedEntity is not null && !blockedEntity.SupportAlertSent)
                    {
                        blockedEntity.SupportAlertSent = true;
                        blockedEntity.UpdatedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
                        await _db.SaveChangesAsync(cancellationToken);
                    }
                }

                await _auditTrail.RecordDiagnosticAsync(
                    category: CheckoutAuditTrailService.CategoryEmailDispatch,
                    externalOrderId: request.ExternalOrderId,
                    auditEventId: request.AuditEventId,
                    action: dedupAction,
                    status: "sent",
                    message: $"E-mail {request.EmailType} enviado com sucesso na tentativa {attemptCounter}.",
                    logLevel: "Info",
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Req 5.6, 6.5, 9.4: esgotadas as tentativas → falha terminante no log + painel,
                // SEM reverter o provisionamento/suspensão commitado e SEM enfileirar alerta interno.
                var sanitized = CheckoutPiiMasker.SanitizeForLog(
                    LogSanitizer.SanitizeException(ex),
                    firstAccessToken: request.FirstAccessToken);

                _logger.LogError(
                    "SendTransactionalEmailJob: falha terminante após {Attempts} tentativa(s) para ExternalOrderId={OrderId} ({EmailType}). Provisionamento permanece íntegro.",
                    attemptCounter, request.ExternalOrderId, request.EmailType);

                await _auditTrail.RecordDiagnosticAsync(
                    category: CheckoutAuditTrailService.CategoryEmailTerminalFailure,
                    externalOrderId: request.ExternalOrderId,
                    auditEventId: request.AuditEventId,
                    action: dedupAction,
                    status: "terminal_failure",
                    message: $"Falha terminante de e-mail {request.EmailType} após {attemptCounter} tentativa(s).",
                    logLevel: "Error",
                    detailsJson: sanitized,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
