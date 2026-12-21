using System;
using System.Net;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Configuration;
using SingularSystem.Jobs;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 7.10: Property 18 — O Aviso_Suporte nunca expõe dados pessoais e escapa o nome de gateway desconhecido.
    /// Validates: Requirements 9.6, 9.7, 9.8, 9.9, 13.11
    /// </summary>
    public sealed class BlockedPurchaseSupportAlertPropertyTests
    {
        private static readonly CheckoutEmailService EmailService = new(new CheckoutOptions());

        // Feature: migracao-gateway-greenn, Property 18: O Aviso_Suporte nunca expõe dados pessoais e escapa o nome de gateway desconhecido
        // Validates: Requirements 9.6, 9.7, 9.8, 9.9
        [Property(MaxTest = 100)]
        public Property Support_alert_never_exposes_pii_and_html_encodes_unknown_gateway(
            NonEmptyString rawGateway,
            PositiveInt orderNum,
            NonEmptyString rawName,
            PositiveInt cpfSeed)
        {
            var gateway = rawGateway.Get.Trim();
            if (string.IsNullOrWhiteSpace(gateway))
            {
                gateway = "Gateway<script>alert(1)</script>";
            }

            var orderId = $"ORD-{orderNum.Get}";
            var cpfDigits = (10000000000L + (cpfSeed.Get % 89999999999L)).ToString();
            var buyerName = $"NomePii_{Math.Abs(rawName.Get.GetHashCode())}";
            var buyerEmail = $"comprador.{orderNum.Get}@pii-guard.example.com";
            var fakeHashCpf = $"hashcpf_{cpfSeed.Get:X8}_secret";

            var request = new CheckoutEmailDispatchRequest(
                Gateway: gateway,
                ExternalOrderId: orderId,
                EmailType: CheckoutEmailType.BlockedPurchaseSupportAlert,
                RecipientEmail: buyerEmail,
                RecipientName: buyerName,
                ActivatedAtUtc: new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc),
                SuspensionReason: $"{cpfDigits}|{fakeHashCpf}");

            var rendered = EmailService.Render(request);
            var combined = rendered.Subject + "\n" + rendered.HtmlBody;

            var noPii = !combined.Contains(cpfDigits, StringComparison.Ordinal)
                && !combined.Contains(fakeHashCpf, StringComparison.Ordinal)
                && !combined.Contains(buyerName, StringComparison.Ordinal)
                && !combined.Contains(buyerEmail, StringComparison.OrdinalIgnoreCase);

            var containsOrderId = combined.Contains(orderId, StringComparison.Ordinal);

            bool gatewayInstructionOk;
            if (string.Equals(gateway, "Kiwify", StringComparison.OrdinalIgnoreCase))
            {
                gatewayInstructionOk = rendered.HtmlBody.Contains("Vendas → localizar pedido → reembolsar", StringComparison.Ordinal);
            }
            else if (string.Equals(gateway, "Greenn", StringComparison.OrdinalIgnoreCase))
            {
                gatewayInstructionOk = rendered.HtmlBody.Contains("Greenn", StringComparison.Ordinal)
                    && rendered.HtmlBody.Contains(orderId, StringComparison.Ordinal)
                    && !rendered.HtmlBody.Contains("Vendas → localizar pedido", StringComparison.Ordinal);
            }
            else
            {
                var encodedGateway = WebUtility.HtmlEncode(gateway);
                var rawHtmlUnsafe = gateway.Contains('<') || gateway.Contains('>');
                gatewayInstructionOk = rendered.HtmlBody.Contains($"<strong>{encodedGateway}</strong>", StringComparison.Ordinal)
                    && (!rawHtmlUnsafe || !rendered.HtmlBody.Contains($"<strong>{gateway}</strong>", StringComparison.Ordinal));
            }

            return (noPii && containsOrderId && gatewayInstructionOk).ToProperty()
                .Label($"Gateway='{gateway}' Order='{orderId}' noPii={noPii} gwOk={gatewayInstructionOk}");
        }

        [Fact]
        public void Support_alert_for_Kiwify_preserves_existing_instruction_text()
        {
            var rendered = EmailService.Render(new CheckoutEmailDispatchRequest(
                Gateway: "Kiwify",
                ExternalOrderId: "KIW-12345",
                EmailType: CheckoutEmailType.BlockedPurchaseSupportAlert,
                RecipientEmail: "suporte@singularsystem.com.br",
                RecipientName: "Comprador Secreto",
                ActivatedAtUtc: new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)));

            Assert.Contains("KIW-12345", rendered.Subject);
            Assert.Contains("acesse a Kiwify em <strong>Vendas → localizar pedido → reembolsar</strong>", rendered.HtmlBody);
            Assert.DoesNotContain("Comprador Secreto", rendered.HtmlBody);
        }

        [Fact]
        public void Support_alert_for_Greenn_cites_Greenn_and_sale_without_invented_menu_path()
        {
            var rendered = EmailService.Render(new CheckoutEmailDispatchRequest(
                Gateway: "Greenn",
                ExternalOrderId: "10900019",
                EmailType: CheckoutEmailType.BlockedPurchaseSupportAlert,
                RecipientEmail: "suporte@singularsystem.com.br",
                RecipientName: "Comprador Secreto",
                ActivatedAtUtc: new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)));

            Assert.Contains("10900019", rendered.Subject);
            Assert.Contains("Greenn", rendered.HtmlBody);
            Assert.Contains("10900019", rendered.HtmlBody);
            Assert.DoesNotContain("Kiwify", rendered.HtmlBody);
            Assert.DoesNotContain("Vendas → localizar pedido", rendered.HtmlBody);
            Assert.DoesNotContain("Comprador Secreto", rendered.HtmlBody);
        }

        [Fact]
        public void Support_alert_for_unknown_gateway_html_encodes_gateway_name()
        {
            var rendered = EmailService.Render(new CheckoutEmailDispatchRequest(
                Gateway: "<script>alert('xss')</script>",
                ExternalOrderId: "UNK-99",
                EmailType: CheckoutEmailType.BlockedPurchaseSupportAlert,
                RecipientEmail: "suporte@singularsystem.com.br",
                RecipientName: null,
                ActivatedAtUtc: new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)));

            Assert.DoesNotContain("<script>", rendered.HtmlBody);
            Assert.Contains("&lt;script&gt;", rendered.HtmlBody);
            Assert.Contains("UNK-99", rendered.HtmlBody);
        }
    }
}
