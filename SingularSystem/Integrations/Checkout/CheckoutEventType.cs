namespace SingularSystem.Integrations.Checkout
{
    /// <summary>
    /// Lista fechada de tipos de eventos de checkout reconhecidos pela Singular System (Req 1.1, 1.5).
    /// Eventos fora desta lista são normalizados para <see cref="Unknown"/>.
    /// </summary>
    public enum CheckoutEventType
    {
        Unknown = 0,
        OrderApproved = 1,
        OrderRefunded = 2,
        Chargeback = 3,
        SubscriptionCanceled = 4,
        SubscriptionRenewed = 5,
        SubscriptionLate = 6,
        SubscriptionTrialStarted = 7,
        SubscriptionTrialCanceled = 8
    }

    public static class CheckoutEventTypeExtensions
    {
        public static string ToNormalizedCode(this CheckoutEventType eventType) => eventType switch
        {
            CheckoutEventType.OrderApproved => "order_approved",
            CheckoutEventType.OrderRefunded => "order_refunded",
            CheckoutEventType.Chargeback => "chargeback",
            CheckoutEventType.SubscriptionCanceled => "subscription_canceled",
            CheckoutEventType.SubscriptionRenewed => "subscription_renewed",
            CheckoutEventType.SubscriptionLate => "subscription_late",
            CheckoutEventType.SubscriptionTrialStarted => "subscription_trial_started",
            CheckoutEventType.SubscriptionTrialCanceled => "subscription_trial_canceled",
            _ => "unknown"
        };

        public static CheckoutEventType FromNormalizedCode(string? code)
        {
            if (string.IsNullOrWhiteSpace(code))
                return CheckoutEventType.Unknown;

            return code.Trim().ToLowerInvariant() switch
            {
                "order_approved" => CheckoutEventType.OrderApproved,
                "order_refunded" => CheckoutEventType.OrderRefunded,
                "chargeback" => CheckoutEventType.Chargeback,
                "subscription_canceled" => CheckoutEventType.SubscriptionCanceled,
                "subscription_renewed" => CheckoutEventType.SubscriptionRenewed,
                "subscription_late" => CheckoutEventType.SubscriptionLate,
                "subscription_trial_started" => CheckoutEventType.SubscriptionTrialStarted,
                "subscription_trial_canceled" => CheckoutEventType.SubscriptionTrialCanceled,
                _ => CheckoutEventType.Unknown
            };
        }
    }
}
