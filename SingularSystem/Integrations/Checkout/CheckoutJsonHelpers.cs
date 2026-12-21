using System;
using System.Globalization;
using System.Text.Json;

namespace SingularSystem.Integrations.Checkout
{
    /// <summary>
    /// Helpers compartilhados de leitura tolerante de JSON para adapters de checkout
    /// (<see cref="KiwifyGatewayAdapter"/> e <see cref="GreennGatewayAdapter"/> — Req 3.13, 14.1).
    /// </summary>
    internal static class CheckoutJsonHelpers
    {
        public static bool TryGetPropertyCaseInsensitive(JsonElement element, string name, out JsonElement value)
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

        public static string? GetStringCaseInsensitive(JsonElement element, string name)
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

        public static string? GetNestedString(JsonElement root, string parentName, string childName)
        {
            if (!TryGetPropertyCaseInsensitive(root, parentName, out var parent))
                return null;

            return GetStringCaseInsensitive(parent, childName);
        }

        public static int? TryGetIntCaseInsensitive(JsonElement element, string name)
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

        public static int? TryGetNestedInt(JsonElement root, params string[] path)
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

        public static DateTime? ParseUtc(string? value)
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
    }
}
