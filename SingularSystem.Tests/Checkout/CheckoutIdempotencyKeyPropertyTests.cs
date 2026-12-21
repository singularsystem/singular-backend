using System;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 3.11: Property 9 — A chave de idempotência isola eventos por Gateway.
    /// Validates: Requirements 4.12, 11.4
    /// </summary>
    public sealed class CheckoutIdempotencyKeyPropertyTests
    {
        // Feature: migracao-gateway-greenn, Property 9: A chave de idempotência isola eventos por Gateway
        // Validates: Requirements 4.12, 11.4
        [Property(MaxTest = 100)]
        public Property Same_ExternalOrderId_and_EventType_produce_distinct_idempotency_keys_for_Kiwify_and_Greenn(
            PositiveInt orderNum,
            byte eventChoice)
        {
            var eventType = (eventChoice % 6) switch
            {
                0 => CheckoutEventType.OrderApproved,
                1 => CheckoutEventType.OrderRefunded,
                2 => CheckoutEventType.Chargeback,
                3 => CheckoutEventType.SubscriptionCanceled,
                4 => CheckoutEventType.SubscriptionLate,
                _ => CheckoutEventType.SubscriptionTrialStarted
            };

            var orderId = orderNum.Get.ToString();
            var kiwify = new KiwifyGatewayAdapter(new KiwifyCheckoutOptions { WebhookToken = "kiw-tok" });
            var greenn = new GreennGatewayAdapter(new GreennCheckoutOptions { WebhookToken = "grn-tok" });

            var kiwKey = kiwify.ExtractIdempotencyKey(new CheckoutEvent
            {
                Gateway = KiwifyGatewayAdapter.CanonicalGatewayName,
                ExternalOrderId = orderId,
                EventType = eventType
            });

            var grnKey = greenn.ExtractIdempotencyKey(new CheckoutEvent
            {
                Gateway = GreennGatewayAdapter.CanonicalGatewayName,
                ExternalOrderId = orderId,
                EventType = eventType
            });

            var ok = kiwKey != grnKey
                && kiwKey.Gateway == "Kiwify"
                && grnKey.Gateway == "Greenn"
                && kiwKey.ExternalOrderId == grnKey.ExternalOrderId
                && kiwKey.EventType == grnKey.EventType
                && grnKey.EventType == eventType.ToNormalizedCode();

            return ok.ToProperty()
                .Label($"Keys collided or malformed: kiw={kiwKey} grn={grnKey}");
        }
    }
}
