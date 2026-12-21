using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services.Antifraud
{
    public sealed record PurchaseBlockDecision(
        bool IsBlocked,
        Guid? MatchedRefundRecordId,
        Guid? BlockedPurchaseId,
        bool AlreadyRefunded,
        DateTime? BlockedAtUtc,
        string? ReasonDiagnostic);

    public interface IPurchaseBlockService
    {
        /// <summary>
        /// Avalia se uma compra nova (<c>OrderApproved</c>/<c>SubscriptionTrialStarted</c> de usuário inexistente)
        /// deve ser bloqueada por histórico de reembolso/chargeback do mesmo <c>Hash_CPF</c> na janela de 12 meses
        /// (Req 8.1, 8.2, 8.3, 8.6, 8.7, 8.10–8.13, 8.15, 8.16, 4.10, 11.15).
        /// </summary>
        Task<PurchaseBlockDecision> EvaluateAsync(
            CheckoutEvent checkoutEvent,
            string? hashCpf,
            Guid? checkoutAuditEventId = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Enfileira o Aviso_Suporte pós-commit para uma compra recém-bloqueada, se ainda não devolvida
        /// e ainda não enfileirada (Req 14.1–14.4, 14.8, 14.9).
        /// </summary>
        Task<bool> EnqueueSupportAlertPostCommitAsync(
            CheckoutEvent checkoutEvent,
            PurchaseBlockDecision decision,
            Guid? checkoutAuditEventId = null,
            CancellationToken cancellationToken = default);
    }

    public sealed class PurchaseBlockService : IPurchaseBlockService
    {
        public const string CategoryPurchaseBlockSkipped = "CheckoutPurchaseBlockSkipped";
        public const string CategoryPurchaseBlocked = "CheckoutPurchaseBlocked";

        private readonly AppDbContext _db;
        private readonly IOptionsMonitor<CheckoutOptions> _optionsMonitor;
        private readonly ICheckoutJobScheduler? _jobScheduler;
        private readonly ICheckoutAuditTrailService? _auditTrail;
        private readonly ILogger<PurchaseBlockService> _logger;
        private readonly TimeProvider _timeProvider;

        /// <summary>
        /// Hook opcional para testes injetarem falhas na consulta de bloqueio (Property 24).
        /// </summary>
        internal Action<CheckoutEvent>? OnBeforeQueryForTesting { get; set; }

        public PurchaseBlockService(
            AppDbContext db,
            IOptionsMonitor<CheckoutOptions> optionsMonitor,
            ICheckoutJobScheduler? jobScheduler = null,
            ICheckoutAuditTrailService? auditTrail = null,
            ILogger<PurchaseBlockService>? logger = null,
            TimeProvider? timeProvider = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
            _jobScheduler = jobScheduler;
            _auditTrail = auditTrail;
            _logger = logger ?? NullLogger<PurchaseBlockService>.Instance;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public async Task<PurchaseBlockDecision> EvaluateAsync(
            CheckoutEvent checkoutEvent,
            string? hashCpf,
            Guid? checkoutAuditEventId = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);

            var options = _optionsMonitor.CurrentValue ?? new CheckoutOptions();
            var orderId = string.IsNullOrWhiteSpace(checkoutEvent.ExternalOrderId)
                ? "unknown"
                : checkoutEvent.ExternalOrderId.Trim();

            if (string.IsNullOrWhiteSpace(options.HashCpfSecret))
            {
                await RecordSkipDiagnosticAsync(
                    orderId,
                    checkoutAuditEventId,
                    "hash_cpf_secret_missing",
                    "Avaliação de bloqueio ignorada: Checkout:HashCpfSecret ausente ou vazia.",
                    cancellationToken);

                return new PurchaseBlockDecision(false, null, null, false, null, "hash_cpf_secret_missing");
            }

            if (string.IsNullOrWhiteSpace(hashCpf))
            {
                await RecordSkipDiagnosticAsync(
                    orderId,
                    checkoutAuditEventId,
                    "hash_cpf_unavailable",
                    "Avaliação de bloqueio ignorada: CPF ausente ou inválido no evento.",
                    cancellationToken);

                return new PurchaseBlockDecision(false, null, null, false, null, "hash_cpf_unavailable");
            }

            // Permite injeção de falha na consulta antes de qualquer mutação (Req 8.13, Property 24).
            OnBeforeQueryForTesting?.Invoke(checkoutEvent);

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var monthsToExpire = Math.Max(1, options.Retention?.MonthsToExpire ?? RetentionPolicy.DefaultMonthsToExpire);
            var countsChargeback = options.Chargeback?.CountsForBlock ?? true;

            // 1. Obtém a BlockReleaseGrant válida (não expirada) mais recente para o HashCpf
            var grants = await _db.BlockReleaseGrants
                .AsNoTracking()
                .Where(g => g.HashCpf == hashCpf)
                .OrderByDescending(g => g.GrantedAtUtc)
                .ToListAsync(cancellationToken);

            var latestValidGrant = grants
                .FirstOrDefault(g => !RetentionPolicy.IsExpired(g.GrantedAtUtc, now, monthsToExpire));

            // 2. Busca RefundRecord do mesmo HashCpf na janela de 12 meses (início inclusivo, fim exclusivo),
            //    respeitando Checkout:Chargeback:CountsForBlock e o escopo temporal da liberação mais recente.
            var refunds = await _db.RefundRecords
                .AsNoTracking()
                .Where(r => r.HashCpf == hashCpf)
                .OrderByDescending(r => r.OccurredAtUtc)
                .ToListAsync(cancellationToken);

            var matchedRefund = refunds.FirstOrDefault(r =>
            {
                if (!countsChargeback && r.Origin == RefundOrigin.Chargeback)
                {
                    return false;
                }

                var occurredUtc = RetentionPolicy.NormalizeUtc(r.OccurredAtUtc);
                if (RetentionPolicy.IsExpired(occurredUtc, now, monthsToExpire))
                {
                    return false;
                }

                if (latestValidGrant is not null)
                {
                    var grantedUtc = RetentionPolicy.NormalizeUtc(latestValidGrant.GrantedAtUtc);
                    if (occurredUtc <= grantedUtc)
                    {
                        return false;
                    }
                }

                return true;
            });

            if (matchedRefund is null)
            {
                return new PurchaseBlockDecision(false, null, null, false, null, null);
            }

            // 3. Idempotência por ExternalOrderId (Req 8.12): não duplica BlockedPurchase se já existir
            var existingBlocked = await _db.BlockedPurchases
                .FirstOrDefaultAsync(b => b.ExternalOrderId == orderId, cancellationToken);

            if (existingBlocked is not null)
            {
                return new PurchaseBlockDecision(
                    IsBlocked: true,
                    MatchedRefundRecordId: existingBlocked.MatchedRefundRecordId,
                    BlockedPurchaseId: existingBlocked.Id,
                    AlreadyRefunded: existingBlocked.RefundedAtUtc.HasValue,
                    BlockedAtUtc: existingBlocked.BlockedAtUtc,
                    ReasonDiagnostic: "existing_blocked_purchase");
            }

            // 4. Ordem invertida (Req 11.10 / 11.15): se já existe diagnóstico de "pedido sem Tenant associado"
            //    para o mesmo ExternalOrderId, marca como devolvida imediatamente ao criar a BlockedPurchase.
            var orphanRefundTimestampUtc = await TryFindOrphanRefundTimestampAsync(orderId, cancellationToken);

            var blocked = new BlockedPurchase
            {
                Id = Guid.NewGuid(),
                ExternalOrderId = orderId,
                HashCpf = hashCpf,
                MatchedRefundRecordId = matchedRefund.Id,
                BlockedAtUtc = now,
                RefundedAtUtc = orphanRefundTimestampUtc,
                ReleasedOrRefundedBy = orphanRefundTimestampUtc.HasValue
                    ? BlockedPurchaseReleaseHandler.SystemWebhookActor
                    : null,
                SupportAlertSent = false,
                CheckoutAuditEventId = checkoutAuditEventId,
                UpdatedAtUtc = now
            };

            _db.BlockedPurchases.Add(blocked);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Compra bloqueada por histórico de reembolso: ExternalOrderId={OrderId}, MatchedRefundRecordId={MatchedRefundId}, AlreadyRefunded={AlreadyRefunded}.",
                orderId, matchedRefund.Id, orphanRefundTimestampUtc.HasValue);

            return new PurchaseBlockDecision(
                IsBlocked: true,
                MatchedRefundRecordId: matchedRefund.Id,
                BlockedPurchaseId: blocked.Id,
                AlreadyRefunded: orphanRefundTimestampUtc.HasValue,
                BlockedAtUtc: blocked.BlockedAtUtc,
                ReasonDiagnostic: orphanRefundTimestampUtc.HasValue
                    ? "blocked_and_immediately_marked_refunded_from_orphan"
                    : "blocked_by_prior_refund");
        }

        public async Task<bool> EnqueueSupportAlertPostCommitAsync(
            CheckoutEvent checkoutEvent,
            PurchaseBlockDecision decision,
            Guid? checkoutAuditEventId = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);
            ArgumentNullException.ThrowIfNull(decision);

            if (!decision.IsBlocked || decision.AlreadyRefunded || _jobScheduler is null)
            {
                return false;
            }

            if (string.Equals(decision.ReasonDiagnostic, "existing_blocked_purchase", StringComparison.Ordinal))
            {
                return false;
            }

            var orderId = string.IsNullOrWhiteSpace(checkoutEvent.ExternalOrderId)
                ? "unknown"
                : checkoutEvent.ExternalOrderId.Trim();

            // Req 14.8 & 14.9: verifica se já foi devolvida ou se o alerta já foi enviado
            var current = await _db.BlockedPurchases
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.ExternalOrderId == orderId, cancellationToken);

            if (current is not null && (current.RefundedAtUtc.HasValue || current.SupportAlertSent))
            {
                return false;
            }

            var options = _optionsMonitor.CurrentValue ?? new CheckoutOptions();
            var supportEmail = string.IsNullOrWhiteSpace(options.SupportEmail)
                ? CheckoutOptions.DefaultSupportEmail
                : options.SupportEmail.Trim();

            // Req 9.2, 14.4: propaga o Gateway do evento (com DefaultGateway de configuração como fallback);
            // NUNCA incluir CPF, Hash_CPF, nome ou e-mail do comprador no pedido de e-mail.
            _jobScheduler.EnqueueEmail(new CheckoutEmailDispatchRequest(
                Gateway: string.IsNullOrWhiteSpace(checkoutEvent.Gateway)
                    ? options.GetEffectiveDefaultGateway()
                    : checkoutEvent.Gateway.Trim(),
                ExternalOrderId: orderId,
                EmailType: CheckoutEmailType.BlockedPurchaseSupportAlert,
                RecipientEmail: supportEmail,
                RecipientName: null,
                ActivatedAtUtc: decision.BlockedAtUtc ?? _timeProvider.GetUtcNow().UtcDateTime,
                AuditEventId: checkoutAuditEventId));

            return true;
        }

        private async Task<DateTime?> TryFindOrphanRefundTimestampAsync(
            string externalOrderId,
            CancellationToken cancellationToken)
        {
            var prefix = $"[{externalOrderId}]";
            var orphanLog = await _db.Logs
                .AsNoTracking()
                .Where(l =>
                    l.Source == CheckoutAuditTrailService.LogSource &&
                    l.EntityType == BlockedPurchaseReleaseHandler.CategoryOrphanRefund &&
                    l.Message.StartsWith(prefix))
                .OrderBy(l => l.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);

            if (orphanLog is null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(orphanLog.Details))
            {
                try
                {
                    using var doc = JsonDocument.Parse(orphanLog.Details);
                    if (doc.RootElement.TryGetProperty("extra", out var extraProp) &&
                        extraProp.ValueKind == JsonValueKind.String)
                    {
                        var extraStr = extraProp.GetString();
                        if (!string.IsNullOrWhiteSpace(extraStr))
                        {
                            using var extraDoc = JsonDocument.Parse(extraStr);
                            if (extraDoc.RootElement.TryGetProperty("eventOccurredAtUtc", out var tsProp) &&
                                tsProp.ValueKind == JsonValueKind.String &&
                                DateTime.TryParse(
                                    tsProp.GetString(),
                                    CultureInfo.InvariantCulture,
                                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                                    out var parsed))
                            {
                                return RetentionPolicy.NormalizeUtc(parsed);
                            }
                        }
                    }
                }
                catch
                {
                    // Fallback seguro para CreatedAt do log
                }
            }

            return RetentionPolicy.NormalizeUtc(orphanLog.CreatedAt);
        }

        private async Task RecordSkipDiagnosticAsync(
            string externalOrderId,
            Guid? auditEventId,
            string status,
            string message,
            CancellationToken cancellationToken)
        {
            _logger.LogWarning(
                "PurchaseBlockService: {Message} ExternalOrderId={OrderId}",
                message, externalOrderId);

            if (_auditTrail is not null)
            {
                await _auditTrail.RecordDiagnosticAsync(
                    category: CategoryPurchaseBlockSkipped,
                    externalOrderId: externalOrderId,
                    auditEventId: auditEventId,
                    action: "evaluate_block",
                    status: status,
                    message: message,
                    logLevel: "Warning",
                    cancellationToken: cancellationToken);
            }
        }
    }

    public static class PurchaseBlockServiceCollectionExtensions
    {
        public static IServiceCollection AddPurchaseBlockService(this IServiceCollection services)
        {
            services.AddScoped<IPurchaseBlockService, PurchaseBlockService>();
            return services;
        }
    }
}
