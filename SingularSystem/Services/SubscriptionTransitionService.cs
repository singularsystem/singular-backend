using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    /// <summary>
    /// Serviço de transições de assinatura autorizadas por eventos de pagamento (Req 1.3, 6.1–6.6).
    /// - Estorno / chargeback / cancelamento → <c>Suspended</c>, preservando integralmente todos os dados do tenant.
    /// - Renovação → recalcula <c>EndDate = StartDate + período</c> e transiciona <c>PastDue → Active</c>
    ///   (sentido inverso do <see cref="SubscriptionExpirationService"/> do Módulo 3).
    /// - Não reimplementa travas 402/403 (reutiliza <c>SubscriptionStatusLockFilter</c> e <c>[PlanFeatureAuthorize]</c> do M3).
    /// </summary>
    public sealed class SubscriptionTransitionService : ISubscriptionTransitionService
    {
        private readonly AppDbContext _db;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly ICheckoutProductPlanResolver _planResolver;
        private readonly ILogger<SubscriptionTransitionService> _logger;

        private readonly ISubscriptionTransitionCore _transitionCore;

        public SubscriptionTransitionService(
            AppDbContext db,
            UserManager<ApplicationUser> userManager,
            ICheckoutProductPlanResolver planResolver,
            ILogger<SubscriptionTransitionService> logger,
            ISubscriptionTransitionCore? transitionCore = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
            _planResolver = planResolver ?? throw new ArgumentNullException(nameof(planResolver));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _transitionCore = transitionCore ?? new SubscriptionTransitionCore();
        }

        public async Task<SubscriptionTransitionResult> SuspendSubscriptionInTransactionAsync(
            CheckoutEvent checkoutEvent,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);

            var (subscription, ownerUser) = await LocateSubscriptionAsync(checkoutEvent, allowEmailFallback: false, cancellationToken);
            if (subscription is null)
            {
                // Req 6.3: estorno/cancelamento sem assinatura correspondente → auditoria, zero efeito, 200 ao gateway.
                _logger.LogInformation(
                    "SubscriptionTransitionService: nenhuma assinatura localizada para ExternalOrderId={OrderId} (evento {EventType}). Nenhum efeito aplicado.",
                    checkoutEvent.ExternalOrderId, checkoutEvent.EventType);

                return new SubscriptionTransitionResult(
                    SubscriptionMatched: false,
                    TenantId: null,
                    RecipientEmail: null,
                    RecipientName: null,
                    PlanName: null,
                    Reason: null,
                    StateChanged: false);
            }

            // Req 6.1: Active ou PastDue → Suspended via núcleo compartilhado (nunca exclui dados do tenant — Req 6.2).
            var decision = _transitionCore.Evaluate(subscription.Status, SubscriptionStatus.Suspended, TransitionTrigger.CheckoutWebhook);
            var stateChanged = false;
            if (decision.Allowed && decision.NewStatus.HasValue)
            {
                subscription.Status = decision.NewStatus.Value;
                subscription.UpdatedAt = DateTime.UtcNow;
                stateChanged = true;
            }

            var reason = checkoutEvent.EventType switch
            {
                CheckoutEventType.OrderRefunded => "Estorno de pagamento confirmado pelo gateway.",
                CheckoutEventType.Chargeback => "Contestação de cobrança (chargeback) registrada pelo gateway.",
                CheckoutEventType.SubscriptionCanceled => "Cancelamento de assinatura confirmado pelo gateway.",
                CheckoutEventType.SubscriptionTrialCanceled => "Cancelamento do teste grátis confirmado pelo gateway.",
                _ => "Assinatura suspensa por evento financeiro."
            };

            return new SubscriptionTransitionResult(
                SubscriptionMatched: true,
                TenantId: subscription.TenantId,
                RecipientEmail: ownerUser?.Email ?? (string.IsNullOrWhiteSpace(checkoutEvent.BuyerEmail) ? null : checkoutEvent.BuyerEmail),
                RecipientName: ownerUser?.FullName ?? checkoutEvent.BuyerName,
                PlanName: subscription.PlanType.ToString(),
                Reason: reason,
                StateChanged: stateChanged);
        }

        public async Task<SubscriptionTransitionResult> RenewSubscriptionInTransactionAsync(
            CheckoutEvent checkoutEvent,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);

            var (subscription, ownerUser) = await LocateSubscriptionAsync(checkoutEvent, allowEmailFallback: true, cancellationToken);
            if (subscription is null)
            {
                _logger.LogInformation(
                    "SubscriptionTransitionService: nenhuma assinatura localizada para renovação ExternalOrderId={OrderId}.",
                    checkoutEvent.ExternalOrderId);

                return new SubscriptionTransitionResult(false, null, null, null, null, null);
            }

            var mapping = !string.IsNullOrWhiteSpace(checkoutEvent.ProductId)
                ? await _planResolver.ResolveAsync(checkoutEvent.Gateway, checkoutEvent.ProductId, cancellationToken)
                : null;

            // Sem mapeamento (payload sem product_id ou produto não mapeado), preserva o período
            // anterior da própria assinatura em vez de cair para 1 mês (evita encurtar planos
            // trimestrais/anuais na renovação).
            int periodMonths;
            var resolvedPeriod = CheckoutPeriodResolver.Resolve(mapping, checkoutEvent);
            if (resolvedPeriod.HasValue)
            {
                periodMonths = resolvedPeriod.Value;
            }
            else
            {
                periodMonths = InferPreviousPeriodMonths(subscription);
                _logger.LogWarning(
                    "SubscriptionTransitionService: renovação sem mapeamento de produto (ProductId='{ProductId}'); usando período anterior de {PeriodMonths} mês(es).",
                    checkoutEvent.ProductId,
                    periodMonths);
            }
            var now = DateTime.UtcNow;

            // Req 1.3: recalcular EndDate como StartDate + período do plano e transicionar PastDue/Suspended → Active
            subscription.StartDate = now;
            subscription.EndDate = subscription.StartDate.AddMonths(periodMonths);
            var renewDecision = _transitionCore.Evaluate(subscription.Status, SubscriptionStatus.Active, TransitionTrigger.CheckoutWebhook);
            var renewStateChanged = false;
            if (renewDecision.Allowed && renewDecision.NewStatus.HasValue)
            {
                subscription.Status = renewDecision.NewStatus.Value;
                renewStateChanged = true;
            }
            subscription.UpdatedAt = now;

            return new SubscriptionTransitionResult(
                SubscriptionMatched: true,
                TenantId: subscription.TenantId,
                RecipientEmail: ownerUser?.Email ?? checkoutEvent.BuyerEmail,
                RecipientName: ownerUser?.FullName ?? checkoutEvent.BuyerName,
                PlanName: subscription.PlanType.ToString(),
                Reason: "Renovação de assinatura confirmada.",
                StateChanged: renewStateChanged);
        }

        public async Task<SubscriptionTransitionResult> MarkPastDueInTransactionAsync(
            CheckoutEvent checkoutEvent,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);

            var (subscription, ownerUser) = await LocateSubscriptionAsync(checkoutEvent, allowEmailFallback: true, cancellationToken);
            if (subscription is null)
            {
                return new SubscriptionTransitionResult(false, null, null, null, null, null, StateChanged: false);
            }

            var lateDecision = _transitionCore.Evaluate(subscription.Status, SubscriptionStatus.PastDue, TransitionTrigger.CheckoutWebhook);
            var lateStateChanged = false;
            if (lateDecision.Allowed && lateDecision.NewStatus.HasValue)
            {
                subscription.Status = lateDecision.NewStatus.Value;
                subscription.UpdatedAt = DateTime.UtcNow;
                lateStateChanged = true;
            }

            return new SubscriptionTransitionResult(
                SubscriptionMatched: true,
                TenantId: subscription.TenantId,
                RecipientEmail: ownerUser?.Email ?? checkoutEvent.BuyerEmail,
                RecipientName: ownerUser?.FullName ?? checkoutEvent.BuyerName,
                PlanName: subscription.PlanType.ToString(),
                Reason: "Pagamento de assinatura em atraso.",
                StateChanged: lateStateChanged);
        }

        /// <summary>
        /// Duração aproximada (em meses, 1..12) do período atual da assinatura. Usada apenas quando
        /// a renovação não traz produto mapeado. Períodos curtos (ex.: teste grátis de 7 dias) = 1 mês.
        /// </summary>
        internal static int InferPreviousPeriodMonths(PlanSubscription subscription)
        {
            if (subscription.EndDate is null || subscription.EndDate.Value <= subscription.StartDate)
            {
                return 1;
            }

            var days = (subscription.EndDate.Value - subscription.StartDate).TotalDays;
            var months = (int)Math.Round(days / 30.4375, MidpointRounding.AwayFromZero);
            return Math.Clamp(months, 1, 12);
        }

        private async Task<(PlanSubscription? Subscription, ApplicationUser? Owner)> LocateSubscriptionAsync(
            CheckoutEvent checkoutEvent,
            bool allowEmailFallback,
            CancellationToken cancellationToken)
        {
            PlanSubscription? subscription = null;
            var isGreenn = string.Equals(checkoutEvent.Gateway, GreennGatewayAdapter.CanonicalGatewayName, StringComparison.OrdinalIgnoreCase);

            if (isGreenn)
            {
                // Greenn (Req 6.3, 6.8, design Componente 6): consulta ExternalSubscriptionId antes de ExternalOrderId
                // para evitar colisão entre espaços numéricos de sale.id e contract.id.
                if (!string.IsNullOrWhiteSpace(checkoutEvent.ExternalSubscriptionId))
                {
                    subscription = await _db.PlanSubscriptions
                        .Where(s => s.ExternalPaymentId == checkoutEvent.ExternalSubscriptionId)
                        .OrderByDescending(s => s.CreatedAt)
                        .FirstOrDefaultAsync(cancellationToken);
                }

                if (subscription is null && !string.IsNullOrWhiteSpace(checkoutEvent.ExternalOrderId))
                {
                    subscription = await _db.PlanSubscriptions
                        .Where(s => s.ExternalPaymentId == checkoutEvent.ExternalOrderId)
                        .OrderByDescending(s => s.CreatedAt)
                        .FirstOrDefaultAsync(cancellationToken);
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(checkoutEvent.ExternalOrderId))
                {
                    subscription = await _db.PlanSubscriptions
                        .Where(s => s.ExternalPaymentId == checkoutEvent.ExternalOrderId)
                        .OrderByDescending(s => s.CreatedAt)
                        .FirstOrDefaultAsync(cancellationToken);
                }

                // Teste grátis: a assinatura criada no trial guarda o subscription_id em ExternalPaymentId;
                // cobranças futuras chegam com order_id novo mas o mesmo subscription_id.
                if (subscription is null && !string.IsNullOrWhiteSpace(checkoutEvent.ExternalSubscriptionId))
                {
                    subscription = await _db.PlanSubscriptions
                        .Where(s => s.ExternalPaymentId == checkoutEvent.ExternalSubscriptionId)
                        .OrderByDescending(s => s.CreatedAt)
                        .FirstOrDefaultAsync(cancellationToken);
                }
            }

            ApplicationUser? owner = null;
            if (subscription is not null)
            {
                owner = await _db.Users
                    .FirstOrDefaultAsync(u => u.TenantId == subscription.TenantId || u.Id == subscription.TenantId, cancellationToken);
                return (subscription, owner);
            }

            if (allowEmailFallback && !string.IsNullOrWhiteSpace(checkoutEvent.BuyerEmail))
            {
                var normalizedEmail = _userManager.NormalizeEmail(checkoutEvent.BuyerEmail.Trim());
                owner = await _db.Users
                    .FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, cancellationToken);

                if (owner is not null &&
                    (string.IsNullOrWhiteSpace(owner.TenantId) ||
                     string.Equals(owner.TenantId, owner.Id, StringComparison.Ordinal)))
                {
                    var tenantId = string.IsNullOrWhiteSpace(owner.TenantId) ? owner.Id : owner.TenantId;
                    subscription = await _db.PlanSubscriptions
                        .Where(s => s.TenantId == tenantId)
                        .OrderByDescending(s => s.CreatedAt)
                        .FirstOrDefaultAsync(cancellationToken);
                }
            }

            return (subscription, owner);
        }
    }
}
