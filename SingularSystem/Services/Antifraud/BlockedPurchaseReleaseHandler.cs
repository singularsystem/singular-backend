using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services.Antifraud
{
    public sealed record BlockedPurchaseRefundResult(
        bool HandledAsBlockedPurchase,
        bool AlreadyRefunded,
        Guid? BlockedPurchaseId);

    public interface IBlockedPurchaseReleaseHandler
    {
        /// <summary>
        /// Avalia se um evento <c>order_refunded</c> ou <c>chargeback</c> refere-se a uma <see cref="BlockedPurchase"/>
        /// pendente (não provisionada). Quando sim, marca <see cref="BlockedPurchase.RefundedAtUtc"/> e
        /// <see cref="BlockedPurchase.ReleasedOrRefundedBy"/> = <c>"sistema/webhook"</c> de forma idempotente,
        /// registra diagnóstico sem dado pessoal e retorna <c>HandledAsBlockedPurchase = true</c> para o chamador
        /// pular <c>RefundRecord</c>, alerta, suspensão e e-mail de suspensão (Req 11.1–11.8, 11.11–11.13).
        /// Compras já provisionadas pela liberação do Admin seguem o fluxo normal (<c>HandledAsBlockedPurchase = false</c>).
        /// </summary>
        Task<BlockedPurchaseRefundResult> TryHandleBlockedPurchaseRefundAsync(
            CheckoutEvent checkoutEvent,
            Guid? auditEventId = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Registra o diagnóstico idempotente "pedido sem Tenant associado" quando não existe nem
        /// <see cref="BlockedPurchase"/> nem Tenant associado ao pedido (Req 11.9, 11.10, 11.15).
        /// </summary>
        Task RecordOrphanRefundDiagnosticAsync(
            CheckoutEvent checkoutEvent,
            Guid? auditEventId = null,
            CancellationToken cancellationToken = default);
    }

    public sealed class BlockedPurchaseReleaseHandler : IBlockedPurchaseReleaseHandler
    {
        public const string CategoryBlockedPurchaseRefunded = "CheckoutBlockedPurchaseRefunded";
        public const string CategoryOrphanRefund = "CheckoutOrphanRefund";
        public const string OrphanMessagePrefix = "pedido sem Tenant associado";
        public const string SystemWebhookActor = "sistema/webhook";

        private readonly AppDbContext _db;
        private readonly ICheckoutAuditTrailService? _auditTrail;
        private readonly ILogger<BlockedPurchaseReleaseHandler> _logger;
        private readonly TimeProvider _timeProvider;

        public BlockedPurchaseReleaseHandler(
            AppDbContext db,
            ICheckoutAuditTrailService? auditTrail = null,
            ILogger<BlockedPurchaseReleaseHandler>? logger = null,
            TimeProvider? timeProvider = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _auditTrail = auditTrail;
            _logger = logger ?? NullLogger<BlockedPurchaseReleaseHandler>.Instance;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public async Task<BlockedPurchaseRefundResult> TryHandleBlockedPurchaseRefundAsync(
            CheckoutEvent checkoutEvent,
            Guid? auditEventId = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);

            var orderId = checkoutEvent.ExternalOrderId?.Trim();
            if (string.IsNullOrWhiteSpace(orderId))
            {
                return new BlockedPurchaseRefundResult(false, false, null);
            }

            var blocked = await _db.BlockedPurchases
                .FirstOrDefaultAsync(b => b.ExternalOrderId == orderId, cancellationToken);

            if (blocked is null)
            {
                return new BlockedPurchaseRefundResult(false, false, null);
            }

            // Compra bloqueada já provisionada após liberação do Admin deixou de ser compra bloqueada:
            // segue o fluxo normal (grava RefundRecord e suspende assinatura).
            if (blocked.ProvisionedAtUtc.HasValue)
            {
                return new BlockedPurchaseRefundResult(false, false, blocked.Id);
            }

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var wasAlreadyRefunded = blocked.RefundedAtUtc.HasValue;

            if (!wasAlreadyRefunded)
            {
                var eventUtc = checkoutEvent.ReceivedAtUtc == default
                    ? now
                    : RetentionPolicy.NormalizeUtc(checkoutEvent.ReceivedAtUtc);

                blocked.RefundedAtUtc = eventUtc;
                blocked.ReleasedOrRefundedBy = SystemWebhookActor;
                blocked.UpdatedAtUtc = now;

                await _db.SaveChangesAsync(cancellationToken);
            }

            _logger.LogInformation(
                "Evento {EventType} para Compra_Bloqueada ExternalOrderId={OrderId} desviado sem RefundRecord/suspensão (AlreadyRefunded={AlreadyRefunded}).",
                checkoutEvent.EventType, orderId, wasAlreadyRefunded);

            if (_auditTrail is not null)
            {
                var status = wasAlreadyRefunded ? "already_refunded" : "marked_refunded";
                var msg = wasAlreadyRefunded
                    ? $"Evento {checkoutEvent.EventType} recebido para compra bloqueada já devolvida; estado preservado."
                    : $"Compra bloqueada marcada como devolvida via {SystemWebhookActor} (evento {checkoutEvent.EventType}).";

                await _auditTrail.RecordDiagnosticAsync(
                    category: CategoryBlockedPurchaseRefunded,
                    externalOrderId: orderId,
                    auditEventId: auditEventId,
                    action: checkoutEvent.EventType.ToString(),
                    status: status,
                    message: msg,
                    logLevel: "Info",
                    cancellationToken: cancellationToken);
            }

            return new BlockedPurchaseRefundResult(
                HandledAsBlockedPurchase: true,
                AlreadyRefunded: wasAlreadyRefunded,
                BlockedPurchaseId: blocked.Id);
        }

        public async Task RecordOrphanRefundDiagnosticAsync(
            CheckoutEvent checkoutEvent,
            Guid? auditEventId = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);

            var orderId = string.IsNullOrWhiteSpace(checkoutEvent.ExternalOrderId)
                ? "unknown"
                : checkoutEvent.ExternalOrderId.Trim();

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var eventUtc = checkoutEvent.ReceivedAtUtc == default
                ? now
                : RetentionPolicy.NormalizeUtc(checkoutEvent.ReceivedAtUtc);

            var prefix = $"[{orderId}]";
            var alreadyLogged = await _db.Logs
                .AsNoTracking()
                .AnyAsync(
                    l => l.Source == CheckoutAuditTrailService.LogSource
                      && l.EntityType == CategoryOrphanRefund
                      && l.Message.StartsWith(prefix),
                    cancellationToken);

            if (alreadyLogged)
            {
                return;
            }

            _logger.LogInformation(
                "Evento {EventType} para ExternalOrderId={OrderId}: {Message}.",
                checkoutEvent.EventType, orderId, OrphanMessagePrefix);

            if (_auditTrail is not null)
            {
                var detailsJson = JsonSerializer.Serialize(new
                {
                    externalOrderId = orderId,
                    eventType = checkoutEvent.EventType.ToString(),
                    eventOccurredAtUtc = eventUtc.ToString("O")
                });

                await _auditTrail.RecordDiagnosticAsync(
                    category: CategoryOrphanRefund,
                    externalOrderId: orderId,
                    auditEventId: auditEventId,
                    action: checkoutEvent.EventType.ToString(),
                    status: "orphan_no_tenant",
                    message: $"{OrphanMessagePrefix} (evento {checkoutEvent.EventType}).",
                    logLevel: "Info",
                    detailsJson: detailsJson,
                    cancellationToken: cancellationToken);
            }
        }
    }

    public static class BlockedPurchaseReleaseHandlerServiceCollectionExtensions
    {
        public static IServiceCollection AddBlockedPurchaseReleaseHandler(this IServiceCollection services)
        {
            services.AddScoped<IBlockedPurchaseReleaseHandler, BlockedPurchaseReleaseHandler>();
            return services;
        }
    }
}
