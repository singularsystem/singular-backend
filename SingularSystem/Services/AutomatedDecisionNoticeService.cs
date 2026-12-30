using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Privacy;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Interfaces;
using SingularSystem.Jobs;
using SingularSystem.Security;
using SingularSystem.Services.Antifraud;

namespace SingularSystem.Services
{
    /// <summary>
    /// Envia aviso transparente ao comprador quando o motor antifraude retém o provisionamento automático
    /// (LGPD Art. 20 §1º — direito à informação e revisão humana de decisão automatizada).
    /// </summary>
    public sealed class AutomatedDecisionNoticeService : IAutomatedDecisionNoticeService
    {
        public const string CategoryBuyerNotice = "AutomatedDecisionBuyerNotice";

        private readonly IEmailService _emailService;
        private readonly ICheckoutEmailService _templateService;
        private readonly ICheckoutAuditTrailService _auditTrail;
        private readonly ISecurityAuditLogger? _securityAuditLogger;
        private readonly ILogger<AutomatedDecisionNoticeService> _logger;

        public AutomatedDecisionNoticeService(
            IEmailService emailService,
            ICheckoutEmailService templateService,
            ICheckoutAuditTrailService auditTrail,
            ILogger<AutomatedDecisionNoticeService> logger,
            ISecurityAuditLogger? securityAuditLogger = null)
        {
            _emailService = emailService ?? throw new ArgumentNullException(nameof(emailService));
            _templateService = templateService ?? throw new ArgumentNullException(nameof(templateService));
            _auditTrail = auditTrail ?? throw new ArgumentNullException(nameof(auditTrail));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _securityAuditLogger = securityAuditLogger;
        }

        public async Task<bool> NotifyBlockedPurchaseBuyerAsync(
            CheckoutEvent checkoutEvent,
            PurchaseBlockDecision decision,
            Guid auditEventId,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);
            ArgumentNullException.ThrowIfNull(decision);

            if (!decision.IsBlocked || decision.AlreadyRefunded)
                return false;

            var buyerEmail = checkoutEvent.BuyerEmail?.Trim();
            if (!ProvisioningService.IsValidEmailFormat(buyerEmail))
                return false;

            var request = new CheckoutEmailDispatchRequest(
                Gateway: checkoutEvent.Gateway,
                ExternalOrderId: checkoutEvent.ExternalOrderId,
                EmailType: CheckoutEmailType.BlockedPurchaseBuyerNotice,
                RecipientEmail: buyerEmail!,
                RecipientName: checkoutEvent.BuyerName,
                SuspensionReason: "Política automatizada de prevenção a fraudes e reembolsos recorrentes.",
                AuditEventId: auditEventId);

            try
            {
                var rendered = _templateService.Render(request);
                await _emailService.SendEmailAsync(buyerEmail!, rendered.Subject, rendered.HtmlBody, isHtml: true);

                await _auditTrail.RecordDiagnosticAsync(
                    category: CategoryBuyerNotice,
                    externalOrderId: checkoutEvent.ExternalOrderId,
                    auditEventId: auditEventId,
                    action: "notify-buyer-art20",
                    status: "sent",
                    message: "Aviso de revisão humana (LGPD Art. 20 §1º) enviado ao titular da compra bloqueada.",
                    cancellationToken: cancellationToken);

                if (_securityAuditLogger is not null)
                {
                    await _securityAuditLogger.LogAsync(new SecurityAuditEntry(
                        EventType: "AutomatedDecisionNoticeSent",
                        Outcome: "Success",
                        TargetEntityType: "BlockedPurchase",
                        TargetEntityId: decision.BlockedPurchaseId?.ToString() ?? checkoutEvent.ExternalOrderId,
                        DetailsJson: $"{{\"gateway\":\"{checkoutEvent.Gateway}\",\"orderId\":\"{checkoutEvent.ExternalOrderId}\"}}"),
                        cancellationToken);
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "AutomatedDecisionNoticeService: falha ao enviar aviso Art. 20 para ExternalOrderId={OrderId}: {Error}",
                    LogSanitizer.Sanitize(checkoutEvent.ExternalOrderId),
                    LogSanitizer.SanitizeException(ex));

                return false;
            }
        }
    }
}
