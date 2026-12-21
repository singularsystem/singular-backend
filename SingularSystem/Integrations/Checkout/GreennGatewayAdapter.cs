using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Services.Antifraud;

namespace SingularSystem.Integrations.Checkout
{
    /// <summary>
    /// Implementação Greenn de <see cref="ICheckoutGatewayAdapter"/>.
    /// - Autenticação por token estático no header <c>X-Webhook-Token</c> comparado em tempo constante
    ///   via <see cref="CryptographicOperations.FixedTimeEquals"/> antes de qualquer desserialização (Req 2.1–2.8, 12.3).
    /// - Leitura dos webhooks <c>sale</c> (<c>saleUpdated</c>) e <c>contract</c> (<c>contractUpdated</c>)
    ///   e mapeamento determinístico conforme a Tabela_Mapeamento validada na Fase 0 (Req 3, 4).
    /// </summary>
    public sealed class GreennGatewayAdapter : ICheckoutGatewayAdapter
    {
        public const string CanonicalGatewayName = "Greenn";
        public const string WebhookTokenHeader = "X-Webhook-Token";

        private readonly GreennCheckoutOptions _options;
        private readonly ILogger<GreennGatewayAdapter>? _logger;

        public GreennGatewayAdapter(
            IOptions<CheckoutOptions> options,
            ILogger<GreennGatewayAdapter>? logger = null)
            : this(options?.Value?.Greenn ?? throw new ArgumentNullException(nameof(options)), logger)
        {
        }

        public GreennGatewayAdapter(
            GreennCheckoutOptions options,
            ILogger<GreennGatewayAdapter>? logger = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _logger = logger;
        }

        public string GatewayName => CanonicalGatewayName;

        public bool IsSecretConfigured() => !string.IsNullOrWhiteSpace(_options.WebhookToken);

        public bool ValidateSignature(byte[] rawBody, HttpRequest httpRequest)
        {
            ArgumentNullException.ThrowIfNull(rawBody);
            ArgumentNullException.ThrowIfNull(httpRequest);

            if (!httpRequest.Headers.TryGetValue(WebhookTokenHeader, out var values) || values.Count == 0)
            {
                return false;
            }

            return ValidateTokenValue(values.ToString());
        }

        /// <summary>
        /// Compara o token recebido no header <c>X-Webhook-Token</c> com o token configurado em tempo constante,
        /// reprovando sem comparar byte a byte quando ausente, vazio ou com tamanho diferente (Req 2.2–2.4, 12.3).
        /// Nunca registra o token em log nem desserializa o corpo (Req 2.7, 2.8).
        /// </summary>
        public bool ValidateTokenValue(string? providedToken)
        {
            if (!IsSecretConfigured() || string.IsNullOrEmpty(providedToken))
            {
                return false;
            }

            var expectedToken = _options.WebhookToken;
            if (providedToken.Length != expectedToken.Length)
            {
                return false;
            }

            var providedBytes = Encoding.UTF8.GetBytes(providedToken);
            var expectedBytes = Encoding.UTF8.GetBytes(expectedToken);

            if (providedBytes.Length != expectedBytes.Length)
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
        }

        public CheckoutEvent Parse(byte[] rawBody)
        {
            ArgumentNullException.ThrowIfNull(rawBody);

            if (rawBody.Length == 0)
            {
                throw new JsonException("Corpo da requisição vazio.");
            }

            using var document = JsonDocument.Parse(rawBody);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("O corpo do webhook deve ser um objeto JSON.");
            }

            var type = CheckoutJsonHelpers.GetStringCaseInsensitive(root, "type")?.Trim();
            var eventName = CheckoutJsonHelpers.GetStringCaseInsensitive(root, "event")?.Trim();
            var currentStatus = CheckoutJsonHelpers.GetStringCaseInsensitive(root, "currentStatus")?.Trim();
            var oldStatus = CheckoutJsonHelpers.GetStringCaseInsensitive(root, "oldStatus")?.Trim();
            var productType = CheckoutJsonHelpers.GetNestedString(root, "product", "type")?.Trim();

            var rawEventType = BuildRawEventType(type, eventName, currentStatus);
            var eventType = MapEventType(type, eventName, currentStatus, oldStatus, productType);

            var isSale = string.Equals(type, "sale", StringComparison.OrdinalIgnoreCase);
            var isContract = string.Equals(type, "contract", StringComparison.OrdinalIgnoreCase);

            string? orderIdRaw;
            string? subscriptionIdRaw;
            string? currentSaleStatusRaw;

            if (isSale)
            {
                // Req 3.4, 3.5, E3: ExternalOrderId de sale.id (fallback currentSale.id);
                // ExternalSubscriptionId de client_has_contract_id (NUNCA sale.contract_id).
                orderIdRaw = FirstNonBlank(
                    CheckoutJsonHelpers.GetNestedString(root, "sale", "id"),
                    CheckoutJsonHelpers.GetNestedString(root, "currentSale", "id"));
                subscriptionIdRaw = CheckoutJsonHelpers.GetStringCaseInsensitive(root, "client_has_contract_id");
                currentSaleStatusRaw = CheckoutJsonHelpers.GetNestedString(root, "sale", "status");
            }
            else if (isContract)
            {
                // Req 3.5, 4.6: ExternalOrderId de currentSale.id; ExternalSubscriptionId de contract.id;
                // CurrentSaleStatus de currentSale.status.
                orderIdRaw = CheckoutJsonHelpers.GetNestedString(root, "currentSale", "id");
                subscriptionIdRaw = CheckoutJsonHelpers.GetNestedString(root, "contract", "id");
                currentSaleStatusRaw = CheckoutJsonHelpers.GetNestedString(root, "currentSale", "status");
            }
            else
            {
                orderIdRaw = FirstNonBlank(
                    CheckoutJsonHelpers.GetNestedString(root, "sale", "id"),
                    CheckoutJsonHelpers.GetNestedString(root, "currentSale", "id"));
                subscriptionIdRaw = FirstNonBlank(
                    CheckoutJsonHelpers.GetNestedString(root, "contract", "id"),
                    CheckoutJsonHelpers.GetStringCaseInsensitive(root, "client_has_contract_id"));
                currentSaleStatusRaw = FirstNonBlank(
                    CheckoutJsonHelpers.GetNestedString(root, "currentSale", "status"),
                    CheckoutJsonHelpers.GetNestedString(root, "sale", "status"));
            }

            var externalOrderId = orderIdRaw?.Trim() ?? string.Empty;
            var externalSubscriptionId = string.IsNullOrWhiteSpace(subscriptionIdRaw) ? null : subscriptionIdRaw.Trim();
            var currentSaleStatus = string.IsNullOrWhiteSpace(currentSaleStatusRaw) ? null : currentSaleStatusRaw.Trim();

            // Req 4.19, Property 10: evento mapeado sem ExternalOrderId nem ExternalSubscriptionId vira Unknown.
            if (eventType != CheckoutEventType.Unknown &&
                string.IsNullOrEmpty(externalOrderId) &&
                string.IsNullOrEmpty(externalSubscriptionId))
            {
                eventType = CheckoutEventType.Unknown;
            }

            var buyerEmail = CheckoutJsonHelpers.GetNestedString(root, "client", "email")?.Trim() ?? string.Empty;
            var buyerNameRaw = CheckoutJsonHelpers.GetNestedString(root, "client", "name");
            var buyerName = string.IsNullOrWhiteSpace(buyerNameRaw) ? null : buyerNameRaw.Trim();

            // Req 3.6, E4: ProductId de offer.hash, com product.id como alternativa.
            var productId = FirstNonBlank(
                CheckoutJsonHelpers.GetNestedString(root, "offer", "hash"),
                CheckoutJsonHelpers.GetNestedString(root, "product", "id"))?.Trim() ?? string.Empty;

            // Req 3.8, 3.9, 14.3: normaliza CPF via BuyerIdentityNormalizer; somente 11 dígitos;
            // ausente ou diferente de 11 dígitos (inclusive CNPJ) fica nulo e registra log sem o valor.
            var rawDocument = CheckoutJsonHelpers.GetNestedString(root, "client", "cpf_cnpj");
            var buyerCpfRaw = BuyerIdentityNormalizer.ExtractValidCpf(rawDocument);
            if (buyerCpfRaw is null)
            {
                _logger?.LogInformation(
                    "GreennGatewayAdapter: campo client.cpf_cnpj ausente ou com quantidade de dígitos diferente de 11; tratado como ausente.");
            }

            var rawJson = Encoding.UTF8.GetString(rawBody);

            return new CheckoutEvent
            {
                Gateway = CanonicalGatewayName,
                ExternalOrderId = externalOrderId,
                ExternalSubscriptionId = externalSubscriptionId,
                TrialEndUtc = null,
                EventType = eventType,
                RawEventType = rawEventType,
                OrderStatus = string.IsNullOrWhiteSpace(currentStatus) ? null : currentStatus,
                CurrentSaleStatus = currentSaleStatus,
                BuyerEmail = buyerEmail,
                BuyerName = buyerName,
                BuyerCpfRaw = buyerCpfRaw,
                ProductId = productId,
                MaxUsers = null,
                PlanFrequency = null,
                PlanPeriodMonths = null,
                RawJson = rawJson,
                ReceivedAtUtc = DateTime.UtcNow
            };
        }

        public CheckoutIdempotencyKey ExtractIdempotencyKey(CheckoutEvent checkoutEvent)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);

            var normalizedEvent = checkoutEvent.EventType != CheckoutEventType.Unknown
                ? checkoutEvent.EventType.ToNormalizedCode()
                : (string.IsNullOrWhiteSpace(checkoutEvent.RawEventType)
                    ? "unknown"
                    : checkoutEvent.RawEventType.Trim().ToLowerInvariant());

            var gateway = string.IsNullOrWhiteSpace(checkoutEvent.Gateway)
                ? CanonicalGatewayName
                : checkoutEvent.Gateway.Trim();

            var orderId = !string.IsNullOrWhiteSpace(checkoutEvent.ExternalOrderId)
                ? checkoutEvent.ExternalOrderId.Trim()
                : (checkoutEvent.ExternalSubscriptionId?.Trim() ?? string.Empty);

            return new CheckoutIdempotencyKey(gateway, orderId, normalizedEvent);
        }

        private static CheckoutEventType MapEventType(
            string? type,
            string? eventName,
            string? currentStatus,
            string? oldStatus,
            string? productType)
        {
            if (string.IsNullOrWhiteSpace(type))
            {
                return CheckoutEventType.Unknown;
            }

            var typeNorm = type.Trim().ToLowerInvariant();
            var eventNorm = eventName?.Trim().ToLowerInvariant() ?? string.Empty;
            var statusNorm = currentStatus?.Trim().ToLowerInvariant() ?? string.Empty;

            if (typeNorm == "contract" && eventNorm == "contractupdated")
            {
                return statusNorm switch
                {
                    "paid" => CheckoutEventType.OrderApproved,
                    "unpaid" => CheckoutEventType.SubscriptionLate,
                    "trialing" => CheckoutEventType.SubscriptionTrialStarted,
                    "canceled" => string.Equals(oldStatus?.Trim(), "trialing", StringComparison.OrdinalIgnoreCase)
                        ? CheckoutEventType.SubscriptionTrialCanceled
                        : CheckoutEventType.SubscriptionCanceled,
                    // pending_payment (incluindo created + currentSale nulo) e demais valores caem em Unknown (Req 4.5, 4.10)
                    _ => CheckoutEventType.Unknown
                };
            }

            if (typeNorm == "sale" && eventNorm == "saleupdated")
            {
                // Req 4.22: nunca usa oldStatus de Webhook_Sale em nenhum critério de mapeamento.
                var isSubscription = string.Equals(productType?.Trim(), "SUBSCRIPTION", StringComparison.OrdinalIgnoreCase);

                return statusNorm switch
                {
                    "paid" => isSubscription ? CheckoutEventType.Unknown : CheckoutEventType.OrderApproved,
                    "refunded" => CheckoutEventType.OrderRefunded,
                    "chargedback" => CheckoutEventType.Chargeback,
                    _ => CheckoutEventType.Unknown
                };
            }

            return CheckoutEventType.Unknown;
        }

        private static string BuildRawEventType(string? type, string? eventName, string? currentStatus)
        {
            if (!string.IsNullOrWhiteSpace(type) && !string.IsNullOrWhiteSpace(currentStatus))
            {
                return $"{type}:{currentStatus}";
            }

            if (!string.IsNullOrWhiteSpace(type))
            {
                return type;
            }

            if (!string.IsNullOrWhiteSpace(eventName))
            {
                return eventName;
            }

            return currentStatus ?? string.Empty;
        }

        private static string? FirstNonBlank(params string?[] candidates)
        {
            foreach (var c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c))
                {
                    return c;
                }
            }

            return null;
        }
    }
}
