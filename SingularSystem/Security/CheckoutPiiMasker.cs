using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SingularSystem.Security
{
    /// <summary>
    /// Mascaramento determinístico de PII específico do painel de auditoria de checkout (Req 8.6, 10.3, 10.5, Property 18):
    /// - E-mails: exatamente 2 primeiros caracteres da parte local + <c>***@domínio</c> (ex.: <c>jo***@exemplo.com</c>).
    /// - Nomes completos: primeiro nome por extenso + iniciais dos demais nomes (ex.: <c>Maria Silva Souza</c> → <c>Maria S. S.</c>).
    /// </summary>
    public static class CheckoutPiiMasker
    {
        private static readonly HashSet<string> EmailFieldNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "email", "customer_email", "buyer_email", "buyerEmail", "payer_email", "mail"
        };

        private static readonly HashSet<string> NameFieldNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "full_name", "fullname", "name", "customer_name", "buyer_name", "buyerName", "first_name", "last_name"
        };

        private static readonly HashSet<string> SensitiveRedactFieldNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "cpf", "cnpj", "document", "phone", "mobile", "telefone", "celular",
            "token", "firstAccessToken", "resetToken", "secret", "password", "newPassword", "senha"
        };

        private static readonly Regex EmailPattern = new(
            @"[a-zA-Z0-9_.+-]+@[a-zA-Z0-9-]+\.[a-zA-Z0-9-.]+",
            RegexOptions.Compiled);

        // Req 3.7, Property 16: mascara CPF formatado (000.000.000-00) e sequências de 11 dígitos sem revelar > 2 dígitos
        private static readonly Regex FormattedCpfPattern = new(
            @"(?<!\d)\d{3}\.\d{3}\.\d{3}-\d{2}(?!\d)",
            RegexOptions.Compiled);

        private static readonly Regex RawCpfDigitsPattern = new(
            @"(?<!\d)\d{11}(?!\d)",
            RegexOptions.Compiled);

        /// <summary>
        /// Mascara um endereço de e-mail como 2 primeiros caracteres + <c>***@domínio</c> (Req 8.6, Property 18).
        /// </summary>
        public static string MaskEmail(string? email)
        {
            if (string.IsNullOrWhiteSpace(email))
                return string.Empty;

            var trimmed = email.Trim();
            var atIndex = trimmed.IndexOf('@');
            if (atIndex <= 0 || atIndex == trimmed.Length - 1)
            {
                var prefixOnly = trimmed.Length >= 2 ? trimmed[..2] : trimmed.PadRight(2, '*');
                return $"{prefixOnly}***";
            }

            var localPart = trimmed[..atIndex];
            var domain = trimmed[(atIndex + 1)..];
            var prefix = localPart.Length >= 2
                ? localPart[..2]
                : localPart.PadRight(2, '_');

            return $"{prefix}***@{domain}";
        }

        /// <summary>
        /// Mascara um nome completo como primeiro nome + inicial(is) dos demais nomes (Req 8.6, Property 18).
        /// </summary>
        public static string MaskFullName(string? fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName))
                return string.Empty;

            var parts = fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return string.Empty;

            if (parts.Length == 1)
                return parts[0];

            var result = new List<string>(parts.Length) { parts[0] };
            for (var i = 1; i < parts.Length; i++)
            {
                result.Add($"{char.ToUpperInvariant(parts[i][0])}.");
            }

            return string.Join(' ', result);
        }

        /// <summary>
        /// Mascara campos de PII dentro de um payload JSON de checkout preservando a estrutura JSON (Req 8.6).
        /// </summary>
        public static string MaskJsonPayload(string rawJson)
        {
            if (string.IsNullOrWhiteSpace(rawJson))
                return rawJson ?? string.Empty;

            try
            {
                var node = JsonNode.Parse(rawJson);
                if (node is null)
                    return rawJson;

                MaskNode(node);
                return node.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
            }
            catch (JsonException)
            {
                return EmailPattern.Replace(rawJson, m => MaskEmail(m.Value));
            }
        }

        /// <summary>
        /// Sanitiza texto livre garantindo remoção de segredos, tokens e e-mails (com máscara de 2 chars).
        /// </summary>
        public static string SanitizeForLog(string? input, string? webhookSecret = null, string? firstAccessToken = null)
        {
            if (string.IsNullOrWhiteSpace(input))
                return string.Empty;

            var text = input;

            if (!string.IsNullOrEmpty(webhookSecret))
            {
                text = text.Replace(webhookSecret, "[REDACTED_SECRET]", StringComparison.Ordinal);
            }

            if (!string.IsNullOrEmpty(firstAccessToken))
            {
                text = text.Replace(firstAccessToken, "[REDACTED_TOKEN]", StringComparison.Ordinal);
                var encoded = Uri.EscapeDataString(firstAccessToken);
                if (!string.Equals(encoded, firstAccessToken, StringComparison.Ordinal))
                {
                    text = text.Replace(encoded, "[REDACTED_TOKEN]", StringComparison.Ordinal);
                }
            }

            text = EmailPattern.Replace(text, m => MaskEmail(m.Value));
            text = LogSanitizer.Sanitize(text);
            text = FormattedCpfPattern.Replace(text, "[REDACTED_CPF]");
            text = RawCpfDigitsPattern.Replace(text, "[REDACTED_CPF]");
            return text;
        }

        private static void MaskNode(JsonNode node)
        {
            if (node is JsonObject obj)
            {
                var keys = new List<string>();
                foreach (var kvp in obj)
                {
                    keys.Add(kvp.Key);
                }

                foreach (var key in keys)
                {
                    var child = obj[key];
                    if (child is null)
                        continue;

                    if (child is JsonValue val && val.TryGetValue<string>(out var strValue))
                    {
                        if (EmailFieldNames.Contains(key))
                        {
                            obj[key] = MaskEmail(strValue);
                        }
                        else if (NameFieldNames.Contains(key))
                        {
                            obj[key] = MaskFullName(strValue);
                        }
                        else if (SensitiveRedactFieldNames.Contains(key))
                        {
                            obj[key] = "[REDACTED]";
                        }
                        else if (EmailPattern.IsMatch(strValue))
                        {
                            obj[key] = EmailPattern.Replace(strValue, m => MaskEmail(m.Value));
                        }
                    }
                    else
                    {
                        MaskNode(child);
                    }
                }
            }
            else if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is not null)
                    {
                        MaskNode(item);
                    }
                }
            }
        }
    }
}
