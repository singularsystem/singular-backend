using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SingularSystem.Security
{
    /// <summary>
    /// Filtro de painel de auditoria baseado em Lista_Campos_Permitidos por caminho completo (Req 12.1–12.7, 12.14, Property 31).
    /// Qualquer campo fora da lista (inclusive campos futuros desconhecidos) é omitido por padrão.
    /// Arrays e objetos cujos filhos sejam todos omitidos desaparecem completamente.
    /// Valores permitidos com formato de e-mail passam por CheckoutPiiMasker.MaskEmail.
    /// Payloads não-JSON retornam "[REDACTED]".
    /// </summary>
    public static class CheckoutAuditFieldAllowlist
    {
        public static readonly ISet<string> AllowedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "order_id",
            "order_ref",
            "order_status",
            "webhook_event_type",
            "Product.product_id",
            "Product.product_name",
            "Subscription.id",
            "Subscription.status",
            "Subscription.plan.name",
            "Subscription.plan.frequency",
            "subscription_id",
            "payment_method",
            "created_at",
            "updated_at",
            "approved_date",
            "refunded_at",
            "Commissions.my_commission",
            "Commissions.currency"
        };

        private static readonly HashSet<string> AllowedPrefixes = BuildAllowedPrefixes();

        private static readonly Regex EmailPattern = new(
            @"[a-zA-Z0-9_.+-]+@[a-zA-Z0-9-]+\.[a-zA-Z0-9-.]+",
            RegexOptions.Compiled);

        private static HashSet<string> BuildAllowedPrefixes()
        {
            var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in AllowedPaths)
            {
                var parts = path.Split('.');
                var current = parts[0];
                for (var i = 0; i < parts.Length - 1; i++)
                {
                    if (i > 0)
                    {
                        current = $"{current}.{parts[i]}";
                    }
                    prefixes.Add(current);
                }
            }
            return prefixes;
        }

        public static string ApplyAllowlist(string? rawJson)
        {
            if (string.IsNullOrWhiteSpace(rawJson))
            {
                return "[REDACTED]";
            }

            JsonNode? root;
            try
            {
                root = JsonNode.Parse(rawJson);
            }
            catch (JsonException)
            {
                return "[REDACTED]";
            }

            if (root is null)
            {
                return "[REDACTED]";
            }

            if (root is JsonObject rootObj)
            {
                var filtered = FilterObject(rootObj, string.Empty) ?? new JsonObject();
                return filtered.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
            }

            // Raiz não-objeto (ex.: array ou literal) sem caminhos permitidos -> objeto vazio ou [REDACTED]
            return "[REDACTED]";
        }

        private static JsonObject? FilterObject(JsonObject source, string parentPath)
        {
            var result = new JsonObject();

            foreach (var kvp in source)
            {
                var fullPath = string.IsNullOrEmpty(parentPath)
                    ? kvp.Key
                    : $"{parentPath}.{kvp.Key}";

                var isDirectlyAllowed = AllowedPaths.Contains(fullPath);
                var hasAllowedDescendants = AllowedPrefixes.Contains(fullPath);

                if (!isDirectlyAllowed && !hasAllowedDescendants)
                {
                    continue;
                }

                var child = kvp.Value;
                if (child is null)
                {
                    if (isDirectlyAllowed)
                    {
                        result[kvp.Key] = null;
                    }
                    continue;
                }

                if (child is JsonObject childObj)
                {
                    if (hasAllowedDescendants)
                    {
                        var filteredChild = FilterObject(childObj, fullPath);
                        if (filteredChild is not null && filteredChild.Count > 0)
                        {
                            result[kvp.Key] = filteredChild;
                        }
                    }
                    // Objeto sem descendentes permitidos é omitido (nunca vaza campos internos não listados)
                }
                else if (child is JsonArray childArr)
                {
                    var filteredArr = FilterArray(childArr, fullPath, isDirectlyAllowed, hasAllowedDescendants);
                    if (filteredArr is not null && filteredArr.Count > 0)
                    {
                        result[kvp.Key] = filteredArr;
                    }
                }
                else if (child is JsonValue val)
                {
                    if (isDirectlyAllowed)
                    {
                        result[kvp.Key] = SanitizeAllowedValue(val);
                    }
                }
            }

            return result.Count > 0 ? result : null;
        }

        private static JsonArray? FilterArray(
            JsonArray source,
            string fullPath,
            bool isDirectlyAllowed,
            bool hasAllowedDescendants)
        {
            var filtered = new JsonArray();

            foreach (var item in source)
            {
                if (item is null)
                {
                    if (isDirectlyAllowed)
                    {
                        filtered.Add(null);
                    }
                    continue;
                }

                if (item is JsonObject objItem)
                {
                    if (hasAllowedDescendants)
                    {
                        var filteredObj = FilterObject(objItem, fullPath);
                        if (filteredObj is not null && filteredObj.Count > 0)
                        {
                            filtered.Add(filteredObj);
                        }
                    }
                }
                else if (item is JsonValue valItem && isDirectlyAllowed)
                {
                    filtered.Add(SanitizeAllowedValue(valItem));
                }
            }

            return filtered.Count > 0 ? filtered : null;
        }

        private static JsonNode? SanitizeAllowedValue(JsonValue val)
        {
            if (val.TryGetValue<string>(out var strValue))
            {
                if (EmailPattern.IsMatch(strValue))
                {
                    var masked = EmailPattern.Replace(strValue, m => CheckoutPiiMasker.MaskEmail(m.Value));
                    return JsonValue.Create(masked);
                }

                return JsonValue.Create(strValue);
            }

            return val.DeepClone();
        }
    }
}
