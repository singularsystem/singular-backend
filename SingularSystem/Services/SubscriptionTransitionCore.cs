using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;

namespace SingularSystem.Services
{
    public sealed class SubscriptionTransitionCore : ISubscriptionTransitionCore
    {
        public TransitionDecision Evaluate(
            SubscriptionStatus current,
            SubscriptionStatus requested,
            TransitionTrigger trigger)
        {
            if (current == requested)
            {
                return new TransitionDecision(
                    Allowed: false,
                    NewStatus: null,
                    DenialReason: $"A assinatura já está no status {current}.");
            }

            if (trigger == TransitionTrigger.AdminAction)
            {
                var allowed = (current, requested) switch
                {
                    (SubscriptionStatus.Active, SubscriptionStatus.Suspended) => true,
                    (SubscriptionStatus.PastDue, SubscriptionStatus.Suspended) => true,
                    (SubscriptionStatus.Suspended, SubscriptionStatus.Active) => true,
                    (SubscriptionStatus.PastDue, SubscriptionStatus.Active) => true,
                    (SubscriptionStatus.Active, SubscriptionStatus.Cancelled) => true,
                    (SubscriptionStatus.PastDue, SubscriptionStatus.Cancelled) => true,
                    (SubscriptionStatus.Suspended, SubscriptionStatus.Cancelled) => true,
                    _ => false
                };

                return allowed
                    ? new TransitionDecision(true, requested, null)
                    : new TransitionDecision(false, null, $"Transição de {current} para {requested} não é permitida pelo painel.");
            }

            // TransitionTrigger.CheckoutWebhook
            var webhookAllowed = (current, requested) switch
            {
                (SubscriptionStatus.Active, SubscriptionStatus.Suspended) => true,
                (SubscriptionStatus.PastDue, SubscriptionStatus.Suspended) => true,
                (SubscriptionStatus.PastDue, SubscriptionStatus.Active) => true,
                (SubscriptionStatus.Suspended, SubscriptionStatus.Active) => true,
                (SubscriptionStatus.Active, SubscriptionStatus.PastDue) => true,
                _ => false
            };

            return webhookAllowed
                ? new TransitionDecision(true, requested, null)
                : new TransitionDecision(false, null, $"Transição de {current} para {requested} não é permitida por webhook.");
        }
    }
}
