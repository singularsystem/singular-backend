using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;

namespace SingularSystem.Integrations.Checkout
{
    /// <summary>
    /// Implementação Kiwify de <see cref="ICheckoutGatewayAdapter"/> (Req 1.1, 1.5, 1.7, 1.10, 2.1–2.7, 4.10).
    /// Contrato oficial validado contra: https://docs.kiwify.com.br/api-reference/webhooks/receiving
    /// - Assinatura enviada no query param <c>signature</c> (configurável em <c>Checkout:Kiwify:SignatureParam</c>).
    /// - Algoritmo default: HMAC-SHA1 hexadecimal minúsculo (40 chars), configurável para SHA256 (64 chars) em <c>Checkout:Kiwify:HmacAlgorithm</c>.
    /// - Comparação em tempo constante via <see cref="CryptographicOperations.FixedTimeEquals"/>.
    /// </summary>
    public sealed class KiwifyGatewayAdapter : ICheckoutGatewayAdapter
    {
        public const string CanonicalGatewayName = "Kiwify";

        private readonly KiwifyCheckoutOptions _options;

        public KiwifyGatewayAdapter(IOptions<CheckoutOptions> options)
            : this(options?.Value?.Kiwify ?? throw new ArgumentNullException(nameof(options)))
        {
        }

        public KiwifyGatewayAdapter(KiwifyCheckoutOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        public string GatewayName => CanonicalGatewayName;

        public bool IsSecretConfigured() => !string.IsNullOrWhiteSpace(_options.WebhookToken);

        public bool ValidateSignature(byte[] rawBody, HttpRequest httpRequest)
        {
            ArgumentNullException.ThrowIfNull(rawBody);
            ArgumentNullException.ThrowIfNull(httpRequest);

            var paramName = string.IsNullOrWhiteSpace(_options.SignatureParam)
                ? "signature"
                : _options.SignatureParam.Trim();

            if (!httpRequest.Query.TryGetValue(paramName, out var values) || values.Count == 0)
            {
                return false;
            }

            var providedSignature = values.ToString();
            return ValidateSignatureValue(rawBody, providedSignature);
        }

        /// <summary>
        /// Valida uma assinatura fornecida diretamente contra o corpo bruto usando HMAC-SHA1 (40 hex)
        /// ou HMAC-SHA256 (64 hex) conforme configuração, em tempo constante (Req 2.1, 2.3, 2.4, 2.7).
        /// </summary>
        public bool ValidateSignatureValue(byte[] rawBody, string? providedSignature)
        {
            ArgumentNullException.ThrowIfNull(rawBody);

            if (!IsSecretConfigured() || string.IsNullOrEmpty(providedSignature))
            {
                return false;
            }

            var isSha256 = IsSha256Algorithm();
            var expectedHexLength = isSha256 ? 64 : 40;

            // Req 2.3: rejeita comprimento diferente do esperado SEM comparação byte a byte dependente do conteúdo.
            if (providedSignature.Length != expectedHexLength)
            {
                return false;
            }

            // Garante que apenas caracteres hexadecimais minúsculos são aceitos (contrato oficial Kiwify).
            for (var i = 0; i < providedSignature.Length; i++)
            {
                var ch = providedSignature[i];
                var isLowerHex = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f');
                if (!isLowerHex)
                {
                    return false;
                }
            }

            var expectedHex = ComputeSignatureHex(rawBody, _options.WebhookToken, isSha256);
            var providedBytes = Encoding.ASCII.GetBytes(providedSignature);
            var expectedBytes = Encoding.ASCII.GetBytes(expectedHex);

            if (providedBytes.Length != expectedBytes.Length)
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
        }

        /// <summary>
        /// Calcula o HMAC hexadecimal minúsculo sobre os bytes brutos do corpo.
        /// Fonte do contrato oficial: https://docs.kiwify.com.br/api-reference/webhooks/receiving
        /// </summary>
        public static string ComputeSignatureHex(byte[] rawBody, string secret, bool useSha256 = false)
        {
            ArgumentNullException.ThrowIfNull(rawBody);
            ArgumentNullException.ThrowIfNull(secret);

            var keyBytes = Encoding.UTF8.GetBytes(secret);
            byte[] hash = useSha256
                ? HMACSHA256.HashData(keyBytes, rawBody)
                : HMACSHA1.HashData(keyBytes, rawBody);

            return Convert.ToHexString(hash).ToLowerInvariant();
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

            var rawEventType = GetStringCaseInsensitive(root, "webhook_event_type") ?? string.Empty;
            var eventType = MapEventType(rawEventType);

            var orderId = GetStringCaseInsensitive(root, "order_id")
                ?? GetStringCaseInsensitive(root, "subscription_id")
                ?? GetNestedString(root, "Subscription", "id")
                ?? string.Empty;

            var subscriptionId = GetStringCaseInsensitive(root, "subscription_id")
                ?? GetNestedString(root, "Subscription", "id");
            var trialEndUtc = ParseUtc(GetNestedString(root, "Subscription", "trial_end")
                ?? GetStringCaseInsensitive(root, "trial_end"));

            var orderStatus = GetStringCaseInsensitive(root, "order_status");

            var buyerEmail = GetNestedString(root, "Customer", "email")
                ?? GetStringCaseInsensitive(root, "customer_email")
                ?? GetStringCaseInsensitive(root, "email")
                ?? string.Empty;

            var buyerName = GetNestedString(root, "Customer", "full_name")
                ?? GetNestedString(root, "Customer", "name")
                ?? GetStringCaseInsensitive(root, "customer_name");

            // Req 3.1, 3.3, 3.5: lê Customer.CPF para uso em memória (Hash_CPF), sem jamais usar SourceIp
            var buyerCpfRaw = GetNestedString(root, "Customer", "CPF")
                ?? GetNestedString(root, "Customer", "cpf");

            var productId = GetStringCaseInsensitive(root, "product_id")
                ?? GetNestedString(root, "Product", "product_id")
                ?? GetNestedString(root, "Product", "id")
                ?? string.Empty;

            var maxUsers = ExtractMaxUsers(root);
            var planFrequency = ExtractPlanFrequency(root);

            var rawJson = Encoding.UTF8.GetString(rawBody);

            return new CheckoutEvent
            {
                Gateway = GatewayName,
                ExternalOrderId = orderId.Trim(),
                ExternalSubscriptionId = string.IsNullOrWhiteSpace(subscriptionId) ? null : subscriptionId.Trim(),
                TrialEndUtc = trialEndUtc,
                EventType = eventType,
                RawEventType = rawEventType.Trim(),
                OrderStatus = orderStatus?.Trim(),
                BuyerEmail = buyerEmail.Trim(),
                BuyerName = buyerName?.Trim(),
                BuyerCpfRaw = string.IsNullOrWhiteSpace(buyerCpfRaw) ? null : buyerCpfRaw.Trim(),
                ProductId = productId.Trim(),
                MaxUsers = maxUsers,
                PlanFrequency = planFrequency,
                PlanPeriodMonths = MapFrequencyToMonths(planFrequency),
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

            return new CheckoutIdempotencyKey(
                checkoutEvent.Gateway,
                checkoutEvent.ExternalOrderId,
                normalizedEvent);
        }

        private bool IsSha256Algorithm() =>
            string.Equals(_options.HmacAlgorithm?.Trim(), "SHA256", StringComparison.OrdinalIgnoreCase);

        private static CheckoutEventType MapEventType(string rawEventType)
        {
            return rawEventType.Trim().ToLowerInvariant() switch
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

        private static string? ExtractPlanFrequency(JsonElement root)
        {
            if (!TryGetPropertyCaseInsensitive(root, "Subscription", out var sub) ||
                !TryGetPropertyCaseInsensitive(sub, "plan", out var plan))
            {
                return null;
            }

            var value = GetStringCaseInsensitive(plan, "frequency")?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }

        /// <summary>
        /// Converte <c>frequency</c> da Kiwify em meses. Semanal e valores desconhecidos retornam null.
        /// </summary>
        internal static int? MapFrequencyToMonths(string? frequency)
        {
            return frequency?.Trim().ToLowerInvariant() switch
            {
                "monthly" => 1,
                "bimonthly" => 2,
                "quarterly" => 3,
                "semi-annually" => 6,
                "annually" => 12,
                _ => null
            };
        }

        private static DateTime? ParseUtc(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            return DateTimeOffset.TryParse(
                value.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed)
                ? parsed.UtcDateTime
                : null;
        }

        private static int? ExtractMaxUsers(JsonElement root)
        {
            // Tenta extrair MaxUsers de campos convencionados pela Neck System no produto/payload Kiwify (Req 4.10).
            int? value = TryGetIntCaseInsensitive(root, "max_users")
                ?? TryGetIntCaseInsensitive(root, "maxUsers")
                ?? TryGetNestedInt(root, "Product", "max_users")
                ?? TryGetNestedInt(root, "Product", "maxUsers")
                ?? TryGetNestedInt(root, "Subscription", "max_users")
                ?? TryGetNestedInt(root, "Subscription", "maxUsers")
                ?? TryGetNestedInt(root, "Subscription", "plan", "max_users")
                ?? TryGetNestedInt(root, "Subscription", "plan", "maxUsers")
                ?? TryGetNestedInt(root, "metadata", "max_users")
                ?? TryGetNestedInt(root, "metadata", "maxUsers")
                ?? TryGetNestedInt(root, "custom_fields", "max_users")
                ?? TryGetNestedInt(root, "custom_fields", "maxUsers");

            return value.HasValue && value.Value > 0 ? value : null;
        }

        private static bool TryGetPropertyCaseInsensitive(JsonElement element, string name, out JsonElement value)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in element.EnumerateObject())
                {
                    if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = prop.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        private static string? GetStringCaseInsensitive(JsonElement element, string name)
        {
            if (!TryGetPropertyCaseInsensitive(element, name, out var prop))
                return null;

            return prop.ValueKind switch
            {
                JsonValueKind.String => prop.GetString(),
                JsonValueKind.Number => prop.GetRawText(),
                _ => null
            };
        }

        private static string? GetNestedString(JsonElement root, string parentName, string childName)
        {
            if (!TryGetPropertyCaseInsensitive(root, parentName, out var parent))
                return null;

            return GetStringCaseInsensitive(parent, childName);
        }

        private static int? TryGetIntCaseInsensitive(JsonElement element, string name)
        {
            if (!TryGetPropertyCaseInsensitive(element, name, out var prop))
                return null;

            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num))
                return num;

            if (prop.ValueKind == JsonValueKind.String &&
                int.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;

            return null;
        }

        private static int? TryGetNestedInt(JsonElement root, params string[] path)
        {
            var current = root;
            for (var i = 0; i < path.Length - 1; i++)
            {
                if (!TryGetPropertyCaseInsensitive(current, path[i], out current) ||
                    current.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }
            }

            return TryGetIntCaseInsensitive(current, path[^1]);
        }
    }
}
