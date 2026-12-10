using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    /// <summary>
    /// Define o período (em meses) da assinatura. Precedência:
    /// (a) <c>Subscription.plan.frequency</c> do evento; (b) <c>PeriodMonths</c> do mapeamento do produto.
    /// Retorna null quando nenhum dos dois existe (o chamador decide o fallback).
    /// </summary>
    public static class CheckoutPeriodResolver
    {
        public static int? Resolve(CheckoutProductPlanMap? mapping, CheckoutEvent checkoutEvent)
        {
            if (checkoutEvent?.PlanPeriodMonths is int fromPlan && fromPlan >= 1)
            {
                return fromPlan;
            }

            return mapping is null ? null : System.Math.Max(1, mapping.PeriodMonths);
        }
    }
}
