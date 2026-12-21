using System.Text;
using System.Text.Json;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 3.12: Testes unitários de extração com as 12 fixtures reais da Greenn,
    /// incluindo <c>CurrentSaleStatus</c>, CNPJ tratado como ausente e payload sem campos.
    /// Validates: Requirements 13.1, 13.3, 13.5
    /// </summary>
    public sealed class GreennFixtureExtractionTests
    {
        private static GreennGatewayAdapter CreateAdapter(CapturingLogger<GreennGatewayAdapter>? logger = null) =>
            new(new GreennCheckoutOptions { WebhookToken = "greenn-tok" }, logger);

        [Fact]
        public void Pix_fixtures_extract_identifiers_buyer_product_and_CurrentSaleStatus()
        {
            var adapter = CreateAdapter();

            var pix03 = adapter.Parse(GreennFixtures.LoadBytes(GreennFixtures.Pix03SalePaid));
            Assert.Equal("Greenn", pix03.Gateway);
            Assert.Equal(CheckoutEventType.Unknown, pix03.EventType);
            Assert.Equal("10900019", pix03.ExternalOrderId);
            Assert.Equal("613756", pix03.ExternalSubscriptionId); // client_has_contract_id, NÃO sale.contract_id (436324)
            Assert.NotEqual("436324", pix03.ExternalSubscriptionId);
            Assert.Equal("paid", pix03.CurrentSaleStatus);
            Assert.Equal("teste.fixture@example.com", pix03.BuyerEmail);
            Assert.Equal("CLIENTE FIXTURE TESTE", pix03.BuyerName);
            Assert.Equal("52998224725", pix03.BuyerCpfRaw);
            Assert.Equal("Pw0iIh", pix03.ProductId);

            var pix04 = adapter.Parse(GreennFixtures.LoadBytes(GreennFixtures.Pix04ContractPaid));
            Assert.Equal(CheckoutEventType.OrderApproved, pix04.EventType);
            Assert.Equal("10900019", pix04.ExternalOrderId);
            Assert.Equal("613756", pix04.ExternalSubscriptionId);
            Assert.Equal("paid", pix04.CurrentSaleStatus);
            Assert.Equal("Pw0iIh", pix04.ProductId);
            Assert.Null(pix04.PlanPeriodMonths);
            Assert.Null(pix04.PlanFrequency);
            Assert.Null(pix04.MaxUsers);

            var pixRef02 = adapter.Parse(GreennFixtures.LoadBytes(GreennFixtures.PixRefund02ContractCanceled));
            Assert.Equal(CheckoutEventType.SubscriptionCanceled, pixRef02.EventType);
            Assert.Equal("refunded", pixRef02.CurrentSaleStatus);
        }

        [Fact]
        public void Card_cancel_and_refund_fixtures_extract_expected_fields_and_CurrentSaleStatus()
        {
            var adapter = CreateAdapter();

            var c1 = adapter.Parse(GreennFixtures.LoadBytes(GreennFixtures.CardCancel01SalePaid));
            Assert.Equal(CheckoutEventType.Unknown, c1.EventType);
            Assert.Equal("10905115", c1.ExternalOrderId);
            Assert.Equal("613905", c1.ExternalSubscriptionId);
            Assert.Equal("paid", c1.CurrentSaleStatus);

            var c2 = adapter.Parse(GreennFixtures.LoadBytes(GreennFixtures.CardCancel02ContractPaid));
            Assert.Equal(CheckoutEventType.OrderApproved, c2.EventType);
            Assert.Equal("10905115", c2.ExternalOrderId);
            Assert.Equal("613905", c2.ExternalSubscriptionId);
            Assert.Equal("paid", c2.CurrentSaleStatus);
            Assert.Equal("teste.fixture@example.com", c2.BuyerEmail);
            Assert.Equal("CLIENTE FIXTURE TESTE", c2.BuyerName);
            Assert.Equal("Pw0iIh", c2.ProductId);

            var c3 = adapter.Parse(GreennFixtures.LoadBytes(GreennFixtures.CardCancel03ContractCanceled));
            Assert.Equal(CheckoutEventType.SubscriptionCanceled, c3.EventType);
            Assert.Equal("paid", c3.CurrentSaleStatus);
            Assert.Equal("613905", c3.ExternalSubscriptionId);

            var c4 = adapter.Parse(GreennFixtures.LoadBytes(GreennFixtures.CardCancel04SaleRefunded));
            Assert.Equal(CheckoutEventType.OrderRefunded, c4.EventType);
            Assert.Equal("10905115", c4.ExternalOrderId);
            Assert.Equal("613905", c4.ExternalSubscriptionId);
            Assert.Equal("refunded", c4.CurrentSaleStatus);

            var r1 = adapter.Parse(GreennFixtures.LoadBytes(GreennFixtures.CardRefund01SaleRefunded));
            Assert.Equal(CheckoutEventType.OrderRefunded, r1.EventType);
            Assert.Equal("10900696", r1.ExternalOrderId);
            Assert.Equal("613793", r1.ExternalSubscriptionId);
            Assert.Equal("refunded", r1.CurrentSaleStatus);

            var r2 = adapter.Parse(GreennFixtures.LoadBytes(GreennFixtures.CardRefund02ContractCanceled));
            Assert.Equal(CheckoutEventType.SubscriptionCanceled, r2.EventType);
            Assert.Equal("613793", r2.ExternalSubscriptionId);
            Assert.Equal("refunded", r2.CurrentSaleStatus);
        }

        [Fact]
        public void Cnpj_14_digits_is_treated_as_absent_and_logged_without_document_value()
        {
            var logger = new CapturingLogger<GreennGatewayAdapter>();
            var adapter = CreateAdapter(logger);

            const string cnpj = "12.345.678/0001-99";
            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = "sale",
                @event = "saleUpdated",
                currentStatus = "paid",
                sale = new { id = 9991 },
                client = new { email = "empresa@example.com", name = "Empresa Teste", cpf_cnpj = cnpj }
            }));

            var ev = adapter.Parse(payload);
            Assert.Null(ev.BuyerCpfRaw);
            Assert.NotEmpty(logger.Messages);
            Assert.DoesNotContain(logger.Messages, m => m.Contains("12345678000199") || m.Contains(cnpj));
        }

        [Fact]
        public void Empty_json_object_does_not_throw_and_leaves_CurrentSaleStatus_null_and_Kiwify_leaves_CurrentSaleStatus_null()
        {
            var greennEv = CreateAdapter().Parse(Encoding.UTF8.GetBytes("{}"));
            Assert.Equal("Greenn", greennEv.Gateway);
            Assert.Equal(CheckoutEventType.Unknown, greennEv.EventType);
            Assert.Equal(string.Empty, greennEv.ExternalOrderId);
            Assert.Null(greennEv.ExternalSubscriptionId);
            Assert.Null(greennEv.CurrentSaleStatus);
            Assert.Null(greennEv.BuyerCpfRaw);

            var kiwifyAdapter = new KiwifyGatewayAdapter(new KiwifyCheckoutOptions { WebhookToken = "kiw-tok" });
            var kiwifyEv = kiwifyAdapter.Parse(Encoding.UTF8.GetBytes("{\"webhook_event_type\":\"order_approved\",\"order_id\":\"kiw-1\",\"order_status\":\"paid\"}"));
            Assert.Null(kiwifyEv.CurrentSaleStatus);
        }
    }
}
