using System;
using System.Collections.Generic;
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
    /// Tasks 3.4, 3.5, 3.6: Properties 3, 4 e 8 do <see cref="GreennGatewayAdapter"/>.
    /// Validates: Requirements 3.1, 3.2, 3.4, 3.5, 3.6, 3.11, 4.11, 13.6
    /// </summary>
    public sealed class GreennAdapterParsePropertyTests
    {
        private static GreennGatewayAdapter CreateAdapter() =>
            new(new GreennCheckoutOptions { WebhookToken = "greenn-test-token" });

        // Feature: migracao-gateway-greenn, Property 3: Parse nunca lança exceção não especificada e sempre marca o Gateway
        // Validates: Requirements 3.1, 3.2, 3.11
        [Property(MaxTest = 100)]
        public Property Parse_either_throws_JsonException_for_invalid_input_or_returns_Greenn_event_without_other_exceptions(
            byte kindChoice,
            string? randomText)
        {
            var adapter = CreateAdapter();

            byte[] payload = (kindChoice % 7) switch
            {
                0 => Array.Empty<byte>(),
                1 => Encoding.UTF8.GetBytes("{not-valid-json"),
                2 => Encoding.UTF8.GetBytes("[1,2,3]"),
                3 => Encoding.UTF8.GetBytes("\"just-a-string\""),
                4 => Encoding.UTF8.GetBytes("42"),
                5 => Encoding.UTF8.GetBytes("{}"),
                _ => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    type = randomText,
                    currentStatus = randomText,
                    client = new { email = randomText }
                }))
            };

            var expectsJsonException = (kindChoice % 7) <= 4;
            try
            {
                var ev = adapter.Parse(payload);
                return (!expectsJsonException && ev.Gateway == "Greenn").ToProperty()
                    .Label($"Expected valid Greenn event, got Gateway='{ev.Gateway}'.");
            }
            catch (JsonException)
            {
                return expectsJsonException.ToProperty()
                    .Label($"JsonException thrown for kind={kindChoice % 7}.");
            }
            catch (Exception ex)
            {
                return false.ToProperty()
                    .Label($"Unexpected exception type {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Feature: migracao-gateway-greenn, Property 4: Extração de identificadores por fallback
        // Validates: Requirements 3.4, 3.5, 3.6
        [Property(MaxTest = 100)]
        public Property Identifier_extraction_follows_fallback_rules_and_never_uses_sale_contract_id(
            bool isSale,
            bool hasSaleId,
            bool hasCurrentSaleId,
            bool hasContractId,
            bool hasClientHasContractId,
            bool hasOfferHash,
            bool hasProductId,
            PositiveInt seed)
        {
            var adapter = CreateAdapter();

            var saleId = 100000 + (seed.Get % 90000);
            var saleContractIdWrong = 400000 + (seed.Get % 90000);
            var currentSaleId = 200000 + (seed.Get % 90000);
            var contractId = 600000 + (seed.Get % 90000);
            var clientHasContractId = 700000 + (seed.Get % 90000);
            var offerHash = $"Off{seed.Get % 9999}";
            var productId = 300000 + (seed.Get % 90000);

            var dict = new Dictionary<string, object?>
            {
                ["type"] = isSale ? "sale" : "contract",
                ["event"] = isSale ? "saleUpdated" : "contractUpdated",
                ["currentStatus"] = "paid"
            };

            var saleObj = new Dictionary<string, object?> { ["contract_id"] = saleContractIdWrong };
            if (hasSaleId) saleObj["id"] = saleId;
            dict["sale"] = saleObj;

            var currentSaleObj = new Dictionary<string, object?>();
            if (hasCurrentSaleId) currentSaleObj["id"] = currentSaleId;
            dict["currentSale"] = currentSaleObj;

            var contractObj = new Dictionary<string, object?>();
            if (hasContractId) contractObj["id"] = contractId;
            dict["contract"] = contractObj;

            if (hasClientHasContractId) dict["client_has_contract_id"] = clientHasContractId;

            var offerObj = new Dictionary<string, object?>();
            if (hasOfferHash) offerObj["hash"] = offerHash;
            dict["offer"] = offerObj;

            var productObj = new Dictionary<string, object?>();
            if (hasProductId) productObj["id"] = productId;
            dict["product"] = productObj;

            var rawBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(dict));
            var ev = adapter.Parse(rawBytes);

            var expectedOrderId = isSale
                ? (hasSaleId ? saleId.ToString() : hasCurrentSaleId ? currentSaleId.ToString() : string.Empty)
                : (hasCurrentSaleId ? currentSaleId.ToString() : string.Empty);

            var expectedSubId = isSale
                ? (hasClientHasContractId ? clientHasContractId.ToString() : null)
                : (hasContractId ? contractId.ToString() : null);

            var expectedProductId = hasOfferHash
                ? offerHash
                : (hasProductId ? productId.ToString() : string.Empty);

            var neverUsedSaleContractId = ev.ExternalSubscriptionId != saleContractIdWrong.ToString();

            var ok = ev.ExternalOrderId == expectedOrderId
                && ev.ExternalSubscriptionId == expectedSubId
                && ev.ProductId == expectedProductId
                && neverUsedSaleContractId;

            return ok.ToProperty()
                .Label($"isSale={isSale} Order={ev.ExternalOrderId}/{expectedOrderId} Sub={ev.ExternalSubscriptionId}/{expectedSubId} Prod={ev.ProductId}/{expectedProductId}");
        }

        // Feature: migracao-gateway-greenn, Property 8: Parse é determinístico
        // Validates: Requirements 4.11, 13.6
        [Property(MaxTest = 100)]
        public Property Parse_applied_twice_to_same_payload_produces_identical_CheckoutEvent_except_ReceivedAtUtc(
            byte fixtureChoice,
            PositiveInt suffix)
        {
            var adapter = CreateAdapter();
            var fixtureName = GreennFixtures.AllFileNames[fixtureChoice % GreennFixtures.AllFileNames.Count];
            var baseText = GreennFixtures.LoadText(fixtureName);
            var rawBody = Encoding.UTF8.GetBytes(baseText.Replace("Pw0iIh", $"Pw0iIh{suffix.Get % 100}"));

            var first = adapter.Parse(rawBody);
            var second = adapter.Parse(rawBody);

            var equal = first.Gateway == second.Gateway
                && first.ExternalOrderId == second.ExternalOrderId
                && first.ExternalSubscriptionId == second.ExternalSubscriptionId
                && first.TrialEndUtc == second.TrialEndUtc
                && first.EventType == second.EventType
                && first.RawEventType == second.RawEventType
                && first.OrderStatus == second.OrderStatus
                && first.CurrentSaleStatus == second.CurrentSaleStatus
                && first.BuyerEmail == second.BuyerEmail
                && first.BuyerName == second.BuyerName
                && first.BuyerCpfRaw == second.BuyerCpfRaw
                && first.ProductId == second.ProductId
                && first.MaxUsers == second.MaxUsers
                && first.PlanFrequency == second.PlanFrequency
                && first.PlanPeriodMonths == second.PlanPeriodMonths
                && first.RawJson == second.RawJson;

            return equal.ToProperty()
                .Label($"Determinism failed for fixture '{fixtureName}'.");
        }
    }
}
