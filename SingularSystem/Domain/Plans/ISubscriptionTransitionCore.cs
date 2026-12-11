using SingularSystem.Domain.Plans.Enums;

namespace SingularSystem.Domain.Plans
{
    public enum TransitionTrigger
    {
        AdminAction,
        CheckoutWebhook
    }

    public sealed record TransitionDecision(bool Allowed, SubscriptionStatus? NewStatus, string? DenialReason);

    public interface ISubscriptionTransitionCore
    {
        /// <summary>
        /// Função pura sobre a Matriz_Transicoes (Requisito 8.1). Usada tanto pelo painel
        /// (TransitionTrigger.AdminAction) quanto pelo webhook (TransitionTrigger.CheckoutWebhook).
        /// </summary>
        TransitionDecision Evaluate(
            SubscriptionStatus current,
            SubscriptionStatus requested,
            TransitionTrigger trigger);
    }
}
