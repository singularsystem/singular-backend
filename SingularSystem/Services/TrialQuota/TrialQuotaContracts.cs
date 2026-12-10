using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services.TrialQuota
{
    public enum TrialReservationOutcome
    {
        Reserved = 1,
        AlreadyCounted = 2,
        SharedWithActiveReservation = 3,
        NotApplicable = 4,
        Denied = 5
    }

    public sealed record TrialQuotaReservationResult(
        TrialReservationOutcome Outcome,
        Guid? ReservationId,
        int Limit,
        int UsedCount,
        DateTime? TrialEndsAtUtc,
        DateTime? ReservationExpiresAtUtc)
    {
        public bool Allowed => Outcome != TrialReservationOutcome.Denied;
    }

    public enum TrialConfirmOutcome
    {
        Confirmed = 1,
        ConfirmedLate = 2,
        NotConsumedLateOverLimit = 3,
        AlreadyConfirmed = 4,
        NotFound = 5
    }

    public interface ITrialQuotaService
    {
        Task<TrialQuotaReservationResult> ReserveAsync(
            string tenantId,
            TrialOperationType operationType,
            string? countingKey,
            CancellationToken cancellationToken = default);

        Task<TrialConfirmOutcome> ConfirmAsync(
            Guid reservationId,
            CancellationToken cancellationToken = default);

        Task ReleaseAsync(
            Guid reservationId,
            CancellationToken cancellationToken = default);
    }

    public static class TrialQuotaLimits
    {
        public const int IaLimit = 3;
        public const int PdfLimit = 5;

        public static int For(TrialOperationType operationType) => operationType switch
        {
            TrialOperationType.Ia => IaLimit,
            TrialOperationType.Pdf => PdfLimit,
            _ => throw new ArgumentOutOfRangeException(nameof(operationType), operationType, "Tipo de operação desconhecido.")
        };

        public static string ToApiCode(TrialOperationType operationType) => operationType switch
        {
            TrialOperationType.Ia => "IA",
            TrialOperationType.Pdf => "PDF",
            _ => throw new ArgumentOutOfRangeException(nameof(operationType), operationType, "Tipo de operação desconhecido.")
        };
    }

    public sealed class TrialQuotaExceededException : Exception
    {
        public const string ErrorCodeValue = "TRIAL_QUOTA_EXCEEDED";

        public TrialOperationType OperationType { get; }
        public int Limit { get; }
        public int UsedCount { get; }
        public DateTime? TrialEndsAtUtc { get; }

        public TrialQuotaExceededException(
            TrialOperationType operationType,
            int limit,
            int usedCount,
            DateTime? trialEndsAtUtc)
            : base(TrialQuotaMessageBuilder.Build(operationType, limit))
        {
            OperationType = operationType;
            Limit = limit;
            UsedCount = usedCount;
            TrialEndsAtUtc = trialEndsAtUtc;
        }

        public TrialQuotaExceededResponse ToResponse() =>
            TrialQuotaExceededResponse.From(OperationType, Limit, UsedCount, TrialEndsAtUtc);
    }

    public static class TrialQuotaReservationResultExtensions
    {
        public static void ThrowIfDenied(this TrialQuotaReservationResult result, TrialOperationType operationType)
        {
            ArgumentNullException.ThrowIfNull(result);
            if (!result.Allowed)
            {
                throw result.ToExceededException(operationType);
            }
        }

        public static TrialQuotaExceededException ToExceededException(
            this TrialQuotaReservationResult result,
            TrialOperationType operationType)
        {
            ArgumentNullException.ThrowIfNull(result);
            return new TrialQuotaExceededException(
                operationType,
                result.Limit,
                result.UsedCount,
                result.TrialEndsAtUtc);
        }
    }

    /// <summary>
    /// Gerador da Mensagem_Cota_Inicial (pt-BR, até 300 caracteres, com limite numérico,
    /// tipo da operação e liberação do limite normal a partir do 8º dia — Req 2.2).
    /// </summary>
    public static class TrialQuotaMessageBuilder
    {
        public const int MaxLength = 300;

        public static string Build(TrialOperationType operationType, int limit)
        {
            var typeLabel = TrialQuotaLimits.ToApiCode(operationType);
            var message =
                $"Você atingiu o limite inicial de {limit} operações de {typeLabel} dos primeiros 7 dias da assinatura. O limite normal do seu plano será liberado automaticamente a partir do 8º dia.";

            return message.Length <= MaxLength ? message : message[..MaxLength];
        }
    }

    /// <summary>
    /// Corpo da resposta HTTP 403 para TRIAL_QUOTA_EXCEEDED (Req 2.1, Property 9).
    /// </summary>
    public sealed class TrialQuotaExceededResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; init; }

        [JsonPropertyName("code")]
        public string Code { get; init; } = TrialQuotaExceededException.ErrorCodeValue;

        [JsonPropertyName("errorCode")]
        public string ErrorCode { get; init; } = TrialQuotaExceededException.ErrorCodeValue;

        [JsonPropertyName("message")]
        public string Message { get; init; } = string.Empty;

        [JsonPropertyName("operationType")]
        public string OperationType { get; init; } = string.Empty;

        [JsonPropertyName("limit")]
        public int Limit { get; init; }

        [JsonPropertyName("usedCount")]
        public int UsedCount { get; init; }

        [JsonPropertyName("trialEndsAtUtc")]
        public string? TrialEndsAtUtc { get; init; }

        public static TrialQuotaExceededResponse From(
            TrialOperationType operationType,
            int limit,
            int usedCount,
            DateTime? trialEndsAtUtc)
        {
            string? isoUtc = null;
            if (trialEndsAtUtc.HasValue)
            {
                var utc = trialEndsAtUtc.Value.Kind == DateTimeKind.Utc
                    ? trialEndsAtUtc.Value
                    : DateTime.SpecifyKind(trialEndsAtUtc.Value.ToUniversalTime(), DateTimeKind.Utc);
                isoUtc = utc.ToString("O");
            }

            return new TrialQuotaExceededResponse
            {
                Success = false,
                Code = TrialQuotaExceededException.ErrorCodeValue,
                ErrorCode = TrialQuotaExceededException.ErrorCodeValue,
                Message = TrialQuotaMessageBuilder.Build(operationType, limit),
                OperationType = TrialQuotaLimits.ToApiCode(operationType),
                Limit = limit,
                UsedCount = usedCount,
                TrialEndsAtUtc = isoUtc
            };
        }
    }

    /// <summary>
    /// Normalizador da Chave_Contagem_PDF e cálculo de SHA-256 (Req 1.18, 1.19, Property 8).
    /// </summary>
    public static class CountingKeyBuilder
    {
        public static string NormalizeDocumentKey(Guid documentId) =>
            NormalizeDocumentKey(documentId.ToString("D"));

        public static string NormalizeDocumentKey(string documentId)
        {
            if (string.IsNullOrWhiteSpace(documentId))
            {
                throw new ArgumentException("documentId não pode ser vazio.", nameof(documentId));
            }

            var normalizedId = Guid.TryParse(documentId.Trim(), out var parsed)
                ? parsed.ToString("D").ToLowerInvariant()
                : documentId.Trim().ToLowerInvariant();

            return $"document:{normalizedId}";
        }

        public static string NormalizeManagementListKey(
            string listType,
            IEnumerable<KeyValuePair<string, string?>>? parameters = null)
        {
            if (string.IsNullOrWhiteSpace(listType))
            {
                throw new ArgumentException("listType não pode ser vazio.", nameof(listType));
            }

            var normalizedType = listType.Trim().ToLowerInvariant();
            if (parameters is null)
            {
                return $"list:{normalizedType}";
            }

            // Nomes em minúsculas, valores com trim, vazio/ausente tratados como iguais, ordem ignorada
            var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in parameters)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    continue;

                var key = kv.Key.Trim().ToLowerInvariant();
                var val = kv.Value?.Trim();
                if (string.IsNullOrEmpty(val))
                {
                    map.Remove(key);
                }
                else
                {
                    map[key] = val.ToLowerInvariant();
                }
            }

            if (map.Count == 0)
            {
                return $"list:{normalizedType}";
            }

            var query = string.Join("&", map.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
            return $"list:{normalizedType}?{query}";
        }

        public static string ComputeHash(string normalizedKey)
        {
            if (string.IsNullOrWhiteSpace(normalizedKey))
            {
                throw new ArgumentException("normalizedKey não pode ser vazio.", nameof(normalizedKey));
            }

            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedKey));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }
    }
}
