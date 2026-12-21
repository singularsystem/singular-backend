using System;
using System.Text;
using System.Text.Json;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Tasks 3.9 e 3.10: Properties 7 e 10 — Tabela_Mapeamento exata + combinações fora da tabela sempre Unknown
    /// e evento sem identificadores nunca escapa como não-Unknown.
    /// Validates: Requirements 4.1–4.10, 4.13, 4.19, 13.3
    /// </summary>
    public sealed class GreennEventMappingPropertyTests
    {
        private static GreennGatewayAdapter CreateAdapter() =>
            new(new GreennCheckoutOptions { WebhookToken = "greenn-token" });

        // Feature: migracao-gateway-greenn, Property 7: Mapeamento de eventos é exato dentro da Tabela_Mapeamento e sempre Unknown fora dela
        // Validates: Requirements 4.1, 4.2, 4.3, 4.4, 4.5, 4.6, 4.7, 4.8, 4.9, 4.10, 4.13
        [Property(MaxTest = 100)]
        public Property Mapping_matches_Tabela_Mapeamento_and_unknown_combinations_produce_Unknown_preserving_RawEventType(
            byte typeChoice,
            byte eventChoice,
            byte statusChoice,
            byte oldStatusChoice,
            byte productTypeChoice)
        {
            var type = (typeChoice % 5) switch
            {
                0 => "contract",
                1 => "sale",
                2 => "checkoutAbandoned",
                3 => "unknownType",
                _ => "CONTRACT"
            };

            var eventName = (eventChoice % 4) switch
            {
                0 => "contractUpdated",
                1 => "saleUpdated",
                2 => "checkoutAbandoned",
                _ => "otherEvent"
            };

            var currentStatus = (statusChoice % 9) switch
            {
                0 => "paid",
                1 => "unpaid",
                2 => "pending_payment",
                3 => "canceled",
                4 => "trialing",
                5 => "refunded",
                6 => "chargedback",
                7 => "refused",
                _ => "waiting_payment"
            };

            var oldStatus = (oldStatusChoice % 5) switch
            {
                0 => "created",
                1 => "pending_payment",
                2 => "processing",
                3 => "trialing",
                _ => "refunded"
            };

            var productType = (productTypeChoice % 3) switch
            {
                0 => "SUBSCRIPTION",
                1 => "TRANSACTION",
                _ => null
            };

            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type,
                @event = eventName,
                currentStatus,
                oldStatus,
                sale = new { id = 101, status = currentStatus },
                currentSale = new { id = 102, status = currentStatus },
                contract = new { id = 201 },
                product = productType is null ? (object)new { id = 301 } : new { id = 301, type = productType },
                client = new { email = "map@example.com" }
            }));

            var ev = CreateAdapter().Parse(payload);

            var typeNorm = type.ToLowerInvariant();
            var eventNorm = eventName.ToLowerInvariant();
            CheckoutEventType expected;

            if (typeNorm == "contract" && eventNorm == "contractupdated")
            {
                expected = currentStatus switch
                {
                    "paid" => CheckoutEventType.OrderApproved,
                    "unpaid" => CheckoutEventType.SubscriptionLate,
                    "trialing" => CheckoutEventType.SubscriptionTrialStarted,
                    "canceled" => oldStatus == "trialing"
                        ? CheckoutEventType.SubscriptionTrialCanceled
                        : CheckoutEventType.SubscriptionCanceled,
                    _ => CheckoutEventType.Unknown
                };
            }
            else if (typeNorm == "sale" && eventNorm == "saleupdated")
            {
                expected = currentStatus switch
                {
                    "paid" => productType == "SUBSCRIPTION"
                        ? CheckoutEventType.Unknown
                        : CheckoutEventType.OrderApproved,
                    "refunded" => CheckoutEventType.OrderRefunded,
                    "chargedback" => CheckoutEventType.Chargeback,
                    _ => CheckoutEventType.Unknown
                };
            }
            else
            {
                expected = CheckoutEventType.Unknown;
            }

            var rawPreserved = !string.IsNullOrWhiteSpace(ev.RawEventType);
            return (ev.EventType == expected && rawPreserved).ToProperty()
                .Label($"type={type} event={eventName} status={currentStatus} old={oldStatus} prodType={productType} => got {ev.EventType}, expected {expected}");
        }

        // Feature: migracao-gateway-greenn, Property 10: Evento sem identificadores nunca escapa como não-Unknown
        // Validates: Requirements 4.19
        [Property(MaxTest = 100)]
        public Property Mapped_event_without_ExternalOrderId_and_ExternalSubscriptionId_always_becomes_Unknown(
            byte caseChoice)
        {
            var (type, eventName, status, prodType) = (caseChoice % 6) switch
            {
                0 => ("contract", "contractUpdated", "paid", "SUBSCRIPTION"),
                1 => ("contract", "contractUpdated", "unpaid", "SUBSCRIPTION"),
                2 => ("contract", "contractUpdated", "canceled", "SUBSCRIPTION"),
                3 => ("contract", "contractUpdated", "trialing", "SUBSCRIPTION"),
                4 => ("sale", "saleUpdated", "paid", "TRANSACTION"),
                _ => ("sale", "saleUpdated", "refunded", "SUBSCRIPTION")
            };

            // Sem sale.id, sem currentSale.id, sem contract.id e sem client_has_contract_id
            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type,
                @event = eventName,
                currentStatus = status,
                oldStatus = "created",
                sale = new { contract_id = 436324 }, // sale.contract_id nunca conta!
                product = new { id = 213761, type = prodType },
                client = new { email = "noid@example.com" }
            }));

            var ev = CreateAdapter().Parse(payload);

            var ok = ev.EventType == CheckoutEventType.Unknown
                && string.IsNullOrEmpty(ev.ExternalOrderId)
                && string.IsNullOrEmpty(ev.ExternalSubscriptionId);

            return ok.ToProperty()
                .Label($"Case {type}/{status} without IDs returned {ev.EventType}");
        }

        [Theory]
        [InlineData(GreennFixtures.Pix01ContractCreatedPending, CheckoutEventType.Unknown)]
        [InlineData(GreennFixtures.Pix02SaleWaitingPayment, CheckoutEventType.Unknown)]
        [InlineData(GreennFixtures.Pix03SalePaid, CheckoutEventType.Unknown)]
        [InlineData(GreennFixtures.Pix04ContractPaid, CheckoutEventType.OrderApproved)]
        [InlineData(GreennFixtures.PixRefund01SaleRefunded, CheckoutEventType.OrderRefunded)]
        [InlineData(GreennFixtures.PixRefund02ContractCanceled, CheckoutEventType.SubscriptionCanceled)]
        [InlineData(GreennFixtures.CardRefund01SaleRefunded, CheckoutEventType.OrderRefunded)]
        [InlineData(GreennFixtures.CardRefund02ContractCanceled, CheckoutEventType.SubscriptionCanceled)]
        [InlineData(GreennFixtures.CardCancel01SalePaid, CheckoutEventType.Unknown)]
        [InlineData(GreennFixtures.CardCancel02ContractPaid, CheckoutEventType.OrderApproved)]
        [InlineData(GreennFixtures.CardCancel03ContractCanceled, CheckoutEventType.SubscriptionCanceled)]
        [InlineData(GreennFixtures.CardCancel04SaleRefunded, CheckoutEventType.OrderRefunded)]
        public void Real_fixtures_map_to_expected_CheckoutEventType(string fixtureName, CheckoutEventType expected)
        {
            var ev = CreateAdapter().Parse(GreennFixtures.LoadBytes(fixtureName));
            Assert.Equal("Greenn", ev.Gateway);
            Assert.Equal(expected, ev.EventType);
        }

        [Theory]
        [InlineData("sale", "saleUpdated", "paid", "created", "TRANSACTION", CheckoutEventType.OrderApproved)]
        [InlineData("contract", "contractUpdated", "unpaid", "paid", "SUBSCRIPTION", CheckoutEventType.SubscriptionLate)]
        [InlineData("contract", "contractUpdated", "canceled", "trialing", "SUBSCRIPTION", CheckoutEventType.SubscriptionTrialCanceled)]
        [InlineData("contract", "contractUpdated", "trialing", "created", "SUBSCRIPTION", CheckoutEventType.SubscriptionTrialStarted)]
        [InlineData("sale", "saleUpdated", "chargedback", "paid", "SUBSCRIPTION", CheckoutEventType.Chargeback)]
        [InlineData("sale", "saleUpdated", "refused", "waiting_payment", "SUBSCRIPTION", CheckoutEventType.Unknown)]
        [InlineData("checkoutAbandoned", "checkoutAbandoned", "abandoned", "", "SUBSCRIPTION", CheckoutEventType.Unknown)]
        public void Table_rows_without_real_fixture_map_as_specified(
            string type,
            string eventName,
            string currentStatus,
            string oldStatus,
            string productType,
            CheckoutEventType expected)
        {
            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type,
                @event = eventName,
                currentStatus,
                oldStatus,
                sale = new { id = 5001, status = currentStatus },
                currentSale = new { id = 5002, status = currentStatus },
                contract = new { id = 6001 },
                product = new { id = 7001, type = productType },
                client = new { email = "row@example.com" }
            }));

            var ev = CreateAdapter().Parse(payload);
            Assert.Equal(expected, ev.EventType);
        }
    }
}
