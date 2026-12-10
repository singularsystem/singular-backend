using System.Text.Json;
using SingularSystem.Security;
using Xunit;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class CheckoutAuditAllowlistKiwifyExampleTests
    {
        private const string KiwifyOrderApprovedExample = """
        {
          "order_id": "kw-ord-20261209-001",
          "order_ref": "REF998877",
          "order_status": "paid",
          "webhook_event_type": "order_approved",
          "subscription_id": "sub-kw-778899",
          "payment_method": "credit_card",
          "card_last4digits": "4242",
          "card_first_digits": "411111",
          "created_at": "2026-12-09T14:20:00Z",
          "updated_at": "2026-12-09T14:20:05Z",
          "approved_date": "2026-12-09T14:20:05Z",
          "refunded_at": null,
          "Product": {
            "product_id": "kiwify-plan-standard",
            "product_name": "Singular Standard Mensal"
          },
          "Subscription": {
            "id": "sub-kw-778899",
            "status": "active",
            "plan": {
              "name": "Plano Standard",
              "frequency": "monthly"
            }
          },
          "Commissions": {
            "my_commission": 4250,
            "currency": "BRL",
            "commissioned_stores": [
              {
                "id": "store-1",
                "email": "coprodutor.secreto@parceiro.com.br",
                "custom_name": "Parceiro Privado"
              }
            ]
          },
          "Customer": {
            "full_name": "Fulano de Tal Exemplo",
            "first_name": "Fulano",
            "email": "fulano.exemplo@dominio-real.com.br",
            "mobile": "+5511999887766",
            "CPF": "123.456.789-09",
            "cnpj": "12.345.678/0001-90",
            "document": "DOC-SECRETO-99",
            "ip": "187.55.120.44",
            "instagram": "@fulano_insta",
            "street": "Rua das Flores",
            "number": "123",
            "complement": "Apto 45",
            "neighborhood": "Centro",
            "city": "Campinas",
            "state": "SP",
            "zipcode": "13010-000"
          },
          "custom_fields": {
            "obs_interna": "valor_custom_sensivel"
          },
          "event_tickets": [
            { "code": "TICKET-SECRETO-01" }
          ]
        }
        """;

        [Fact]
        public void Real_Kiwify_example_payload_keeps_all_allowed_fields_and_hides_all_pii_fields()
        {
            var masked = CheckoutAuditFieldAllowlist.ApplyAllowlist(KiwifyOrderApprovedExample);

            using var doc = JsonDocument.Parse(masked);
            var root = doc.RootElement;

            // (a) Todos os campos da Lista_Campos_Permitidos presentes no exemplo aparecem
            Assert.Equal("kw-ord-20261209-001", root.GetProperty("order_id").GetString());
            Assert.Equal("REF998877", root.GetProperty("order_ref").GetString());
            Assert.Equal("paid", root.GetProperty("order_status").GetString());
            Assert.Equal("order_approved", root.GetProperty("webhook_event_type").GetString());
            Assert.Equal("sub-kw-778899", root.GetProperty("subscription_id").GetString());
            Assert.Equal("credit_card", root.GetProperty("payment_method").GetString());
            Assert.Equal("2026-12-09T14:20:00Z", root.GetProperty("created_at").GetString());
            Assert.Equal("2026-12-09T14:20:05Z", root.GetProperty("updated_at").GetString());
            Assert.Equal("2026-12-09T14:20:05Z", root.GetProperty("approved_date").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("refunded_at").ValueKind);

            Assert.Equal("kiwify-plan-standard", root.GetProperty("Product").GetProperty("product_id").GetString());
            Assert.Equal("Singular Standard Mensal", root.GetProperty("Product").GetProperty("product_name").GetString());

            Assert.Equal("sub-kw-778899", root.GetProperty("Subscription").GetProperty("id").GetString());
            Assert.Equal("active", root.GetProperty("Subscription").GetProperty("status").GetString());
            Assert.Equal("Plano Standard", root.GetProperty("Subscription").GetProperty("plan").GetProperty("name").GetString());
            Assert.Equal("monthly", root.GetProperty("Subscription").GetProperty("plan").GetProperty("frequency").GetString());

            Assert.Equal(4250, root.GetProperty("Commissions").GetProperty("my_commission").GetInt32());
            Assert.Equal("BRL", root.GetProperty("Commissions").GetProperty("currency").GetString());

            // (b) Nenhum dado pessoal ou campo fora da allowlist aparece em nenhuma posição da saída
            var forbidden = new[]
            {
                "Fulano de Tal Exemplo", "Fulano", "fulano.exemplo@dominio-real.com.br",
                "+5511999887766", "123.456.789-09", "12.345.678/0001-90", "DOC-SECRETO-99",
                "187.55.120.44", "@fulano_insta", "Rua das Flores", "Apto 45", "Campinas",
                "13010-000", "4242", "411111", "valor_custom_sensivel", "TICKET-SECRETO-01",
                "coprodutor.secreto@parceiro.com.br", "Parceiro Privado",
                "Customer", "custom_fields", "event_tickets", "commissioned_stores"
            };

            foreach (var item in forbidden)
            {
                Assert.DoesNotContain(item, masked);
            }
        }

        [Fact]
        public void Unknown_future_field_with_fictional_pii_never_appears_in_output()
        {
            using var doc = JsonDocument.Parse(KiwifyOrderApprovedExample);
            var rawWithFutureField = KiwifyOrderApprovedExample.Replace(
                "\"order_ref\": \"REF998877\",",
                "\"order_ref\": \"REF998877\", \"future_kiwify_biometric_token\": \"BIO-PII-FICTICIO-999\",");

            var masked = CheckoutAuditFieldAllowlist.ApplyAllowlist(rawWithFutureField);

            Assert.Contains("kw-ord-20261209-001", masked);
            Assert.DoesNotContain("future_kiwify_biometric_token", masked);
            Assert.DoesNotContain("BIO-PII-FICTICIO-999", masked);
        }
    }
}
