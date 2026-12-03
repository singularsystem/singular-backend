using Microsoft.AspNetCore.Http;

namespace SingularSystem.Integrations.Checkout
{
    /// <summary>
    /// Chave composta de idempotência de checkout, desacoplada do enum de assinatura (Req 3.1, 3.6, ADR-005).
    /// </summary>
    public readonly record struct CheckoutIdempotencyKey(
        string Gateway,
        string ExternalOrderId,
        string EventType);

    /// <summary>
    /// Contrato do adapter de gateway de checkout (Req 1.10, ADR-005).
    /// Isola parsing de payload e validação de assinatura específicos de cada gateway (Kiwify, Hotmart, Asaas, Stripe),
    /// mantendo o núcleo de idempotência, provisionamento e auditoria completamente agnóstico.
    /// </summary>
    public interface ICheckoutGatewayAdapter
    {
        /// <summary>
        /// Identificador canônico do gateway (ex.: "Kiwify").
        /// </summary>
        string GatewayName { get; }

        /// <summary>
        /// Indica se o segredo de webhook está devidamente configurado para o gateway.
        /// </summary>
        bool IsSecretConfigured();

        /// <summary>
        /// Valida a assinatura HMAC do payload bruto extraindo a assinatura da requisição HTTP
        /// (ex.: query param <c>signature</c> no Kiwify).
        /// </summary>
        bool ValidateSignature(byte[] rawBody, HttpRequest httpRequest);

        /// <summary>
        /// Faz o parsing do corpo bruto JSON do gateway para o modelo normalizado <see cref="CheckoutEvent"/>.
        /// Lança <see cref="System.Text.Json.JsonException"/> quando o corpo não é JSON válido.
        /// </summary>
        CheckoutEvent Parse(byte[] rawBody);

        /// <summary>
        /// Extrai a chave única de idempotência <c>(Gateway, ExternalOrderId, EventType)</c>.
        /// </summary>
        CheckoutIdempotencyKey ExtractIdempotencyKey(CheckoutEvent checkoutEvent);
    }
}
