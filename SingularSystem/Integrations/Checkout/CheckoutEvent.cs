using System;
using System.Text.Json.Serialization;

namespace SingularSystem.Integrations.Checkout
{
    /// <summary>
    /// Modelo normalizado de evento de checkout produzido por um <see cref="ICheckoutGatewayAdapter"/>
    /// (Req 1.1, 1.5, 1.10, 4.10).
    /// </summary>
    public sealed class CheckoutEvent
    {
        public string Gateway { get; init; } = string.Empty;
        public string ExternalOrderId { get; init; } = string.Empty;
        public CheckoutEventType EventType { get; init; } = CheckoutEventType.Unknown;

        /// <summary>
        /// Identificador da assinatura no gateway (estável entre trial e cobranças futuras), quando presente no payload.
        /// </summary>
        public string? ExternalSubscriptionId { get; init; }

        /// <summary>
        /// Fim do período de teste grátis (UTC), quando informado pelo gateway.
        /// </summary>
        public DateTime? TrialEndUtc { get; init; }

        /// <summary>
        /// Tipo de evento original informado pelo gateway (útil para auditoria quando Unknown).
        /// </summary>
        public string RawEventType { get; init; } = string.Empty;

        public string? OrderStatus { get; init; }
        public string BuyerEmail { get; init; } = string.Empty;
        public string? BuyerName { get; init; }
        public string ProductId { get; init; } = string.Empty;

        /// <summary>
        /// Número de usuários contratados para planos Empresa extraído do payload do produto Kiwify (Req 4.10).
        /// </summary>
        public int? MaxUsers { get; init; }

        /// <summary>
        /// Corpo JSON bruto mantido exclusivamente em memória durante a execução (nunca serializado em respostas/logs).
        /// </summary>
        [JsonIgnore]
        public string? RawJson { get; init; }

        public DateTime ReceivedAtUtc { get; init; } = DateTime.UtcNow;
    }
}
