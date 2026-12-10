using System;
using System.Text;

namespace SingularSystem.Services.Antifraud
{
    /// <summary>
    /// Normalização de CPF (somente dígitos ASCII 0-9, idempotente; válido com 11 dígitos),
    /// extração total e determinística de Domínio_Email e gerador de diagnóstico sem PII
    /// (Req 3.1, 3.2, 3.3, 3.4, 3.9, 7.1).
    /// </summary>
    public static class BuyerIdentityNormalizer
    {
        public const int MaxEmailDomainLength = 255;

        /// <summary>
        /// Remove todos os caracteres que não sejam dígitos ASCII de '0' a '9'. Idempotente (Req 3.1, Property 12).
        /// </summary>
        public static string NormalizeCpf(string? raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return string.Empty;
            }

            var sb = new StringBuilder(raw.Length);
            foreach (var ch in raw)
            {
                if (ch >= '0' && ch <= '9')
                {
                    sb.Append(ch);
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// Devolve o CPF normalizado de 11 dígitos ou nulo caso ausente ou comprimento != 11 (Req 3.3, 3.4).
        /// </summary>
        public static string? ExtractValidCpf(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var digits = NormalizeCpf(raw);
            return digits.Length == 11 ? digits : null;
        }

        /// <summary>
        /// Extrai o Domínio_Email: exige exatamente um '@' com texto não vazio antes e depois.
        /// Retorna texto após '@', trim, minúsculas, truncado em 255 caracteres; nulo caso inválido; nunca lança (Req 3.2, 3.3, 3.9, Property 13).
        /// </summary>
        public static string? ExtractEmailDomain(string? rawEmail)
        {
            if (string.IsNullOrWhiteSpace(rawEmail))
            {
                return null;
            }

            var trimmed = rawEmail.Trim();
            var firstAt = trimmed.IndexOf('@');
            if (firstAt <= 0)
            {
                return null;
            }

            var lastAt = trimmed.LastIndexOf('@');
            if (lastAt != firstAt)
            {
                return null;
            }

            var localPart = trimmed[..firstAt].Trim();
            var domainPart = trimmed[(firstAt + 1)..].Trim();
            if (string.IsNullOrEmpty(localPart) || string.IsNullOrEmpty(domainPart))
            {
                return null;
            }

            var lower = domainPart.ToLowerInvariant();
            return lower.Length <= MaxEmailDomainLength
                ? lower
                : lower[..MaxEmailDomainLength];
        }

        /// <summary>
        /// Constrói mensagem de diagnóstico de campo ausente contendo exclusivamente o nome do campo
        /// e o identificador do evento, sem nenhum outro dado pessoal (Req 7.1, Property 21).
        /// </summary>
        public static string BuildMissingFieldDiagnostic(string fieldName, string eventIdentifier)
        {
            var safeField = string.IsNullOrWhiteSpace(fieldName) ? "unknown_field" : fieldName.Trim();
            var safeEvent = string.IsNullOrWhiteSpace(eventIdentifier) ? "unknown_event" : eventIdentifier.Trim();
            return $"Campo ausente no evento de checkout: campo={safeField}; evento={safeEvent}.";
        }
    }
}
