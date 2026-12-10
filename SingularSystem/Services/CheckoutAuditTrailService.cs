using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SingularSystem.Models.Entities;
using SingularSystem.Security;

namespace SingularSystem.Services
{
    public interface ICheckoutAuditTrailService
    {
        /// <summary>
        /// Registra de forma imutável (insert-only) a recepção de um evento de checkout com payload cifrado (Req 10.1, 10.4).
        /// </summary>
        Task<CheckoutAuditEvent> RecordReceptionAsync(
            string gateway,
            string externalOrderId,
            string eventType,
            string? sourceIp,
            string result,
            byte[] rawPayload,
            string? hangfireJobId = null,
            string? failureReason = null,
            DateTime? receivedAtUtc = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Registra entrada diagnóstica insert-only correlacionada por ExternalOrderId (jobs, retries, falhas, e-mails, alertas).
        /// </summary>
        Task RecordDiagnosticAsync(
            string category,
            string externalOrderId,
            Guid? auditEventId,
            string action,
            string status,
            string message,
            string logLevel = "Info",
            string? detailsJson = null,
            Guid? actorUserId = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Descriptografa o payload bruto exclusivamente para auditor autorizado, registrando a própria consulta
        /// de forma imutável antes de retornar o conteúdo (Req 8.3, 8.6, 10.8).
        /// </summary>
        Task<(CheckoutAuditEvent? AuditEvent, string? Payload)> DecryptPayloadForAdminAsync(
            Guid auditEventId,
            Guid adminUserId,
            string? sourceIp,
            bool revealPii,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Descriptografa o payload bruto para uso interno exclusivo de processamento/reconciliação do job.
        /// </summary>
        byte[] DecryptPayloadForInternalProcessing(CheckoutAuditEvent auditEvent);

        /// <summary>
        /// Retorna todos os logs diagnósticos correlacionados a um ExternalOrderId ordenados por timestamp UTC crescente.
        /// </summary>
        Task<List<Log>> GetDiagnosticsByOrderIdAsync(string externalOrderId, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Serviço de trilha de auditoria imutável (insert-only) para o Módulo 4 (Req 8.3, 8.5, 8.6, 10.1–10.8).
    /// Nunca referencia <see cref="ProcessedWebhookEvent"/> (isolamento imposto na camada de dados — Req 8.10).
    /// </summary>
    public sealed class CheckoutAuditTrailService : ICheckoutAuditTrailService
    {
        public const string LogSource = "CheckoutModule";
        public const string CategoryJobEnqueued = "CheckoutJobEnqueued";
        public const string CategoryEnqueueFailed = "CheckoutEnqueueFailed";
        public const string CategoryJobExecution = "CheckoutJobExecution";
        public const string CategoryJobTerminalFailure = "CheckoutJobTerminalFailure";
        public const string CategoryEmailDispatch = "CheckoutEmailDispatch";
        public const string CategoryEmailTerminalFailure = "CheckoutEmailTerminalFailure";
        public const string CategoryInternalAlert = "CheckoutInternalAlert";
        public const string CategoryAuditPayloadRead = "CheckoutAuditPayloadRead";
        public const string CategoryAuditPiiReveal = "CheckoutAuditPiiReveal";
        public const string CategoryReconcile = "CheckoutReconcile";
        public const string CategoryReprocess = "CheckoutManualReprocess";

        private static readonly HashSet<string> AllowedResults = new(StringComparer.Ordinal)
        {
            CheckoutAuditEvent.ResultAceito,
            CheckoutAuditEvent.ResultRejeitado,
            CheckoutAuditEvent.ResultDuplicado,
            CheckoutAuditEvent.ResultNaoMapeado
        };

        private readonly AppDbContext _db;
        private readonly CheckoutPayloadProtector _protector;
        private readonly ILogger<CheckoutAuditTrailService> _logger;

        public CheckoutAuditTrailService(
            AppDbContext db,
            CheckoutPayloadProtector protector,
            ILogger<CheckoutAuditTrailService> logger)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _protector = protector ?? throw new ArgumentNullException(nameof(protector));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<CheckoutAuditEvent> RecordReceptionAsync(
            string gateway,
            string externalOrderId,
            string eventType,
            string? sourceIp,
            string result,
            byte[] rawPayload,
            string? hangfireJobId = null,
            string? failureReason = null,
            DateTime? receivedAtUtc = null,
            CancellationToken cancellationToken = default)
        {
            if (!AllowedResults.Contains(result))
            {
                throw new ArgumentException(
                    $"Resultado de auditoria inválido '{result}'. Valores permitidos: aceito, rejeitado, duplicado, nao-mapeado.",
                    nameof(result));
            }

            var encrypted = _protector.Protect(rawPayload ?? Array.Empty<byte>());
            var sanitizedFailure = string.IsNullOrWhiteSpace(failureReason)
                ? null
                : Truncate(CheckoutPiiMasker.SanitizeForLog(failureReason), 2000);

            var audit = new CheckoutAuditEvent
            {
                Id = Guid.NewGuid(),
                ReceivedAtUtc = receivedAtUtc ?? DateTime.UtcNow,
                Gateway = Truncate(string.IsNullOrWhiteSpace(gateway) ? "Unknown" : gateway.Trim(), 50),
                ExternalOrderId = Truncate(string.IsNullOrWhiteSpace(externalOrderId) ? "unknown" : externalOrderId.Trim(), 255),
                EventType = Truncate(string.IsNullOrWhiteSpace(eventType) ? "unknown" : eventType.Trim(), 50),
                SourceIp = string.IsNullOrWhiteSpace(sourceIp) ? null : Truncate(sourceIp.Trim(), 64),
                Result = result,
                EncryptedPayload = encrypted,
                HangfireJobId = string.IsNullOrWhiteSpace(hangfireJobId) ? null : Truncate(hangfireJobId.Trim(), 100),
                FailureReason = sanitizedFailure
            };

            _db.CheckoutAuditEvents.Add(audit);
            await _db.SaveChangesAsync(cancellationToken);

            return audit;
        }

        public async Task RecordDiagnosticAsync(
            string category,
            string externalOrderId,
            Guid? auditEventId,
            string action,
            string status,
            string message,
            string logLevel = "Info",
            string? detailsJson = null,
            Guid? actorUserId = null,
            CancellationToken cancellationToken = default)
        {
            var sanitizedMessage = CheckoutPiiMasker.SanitizeForLog(message);
            var safeOrderId = string.IsNullOrWhiteSpace(externalOrderId) ? "unknown" : externalOrderId.Trim();

            var payloadObj = new
            {
                externalOrderId = safeOrderId,
                status,
                timestampUtc = DateTime.UtcNow.ToString("O"),
                extra = string.IsNullOrWhiteSpace(detailsJson) ? null : CheckoutPiiMasker.SanitizeForLog(detailsJson)
            };

            var details = Truncate(JsonSerializer.Serialize(payloadObj), 2000);

            var entry = new Log
            {
                ID = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                LogLevel = Truncate(logLevel, 50),
                Message = Truncate($"[{safeOrderId}] {sanitizedMessage}", 255),
                Source = LogSource,
                Details = details,
                UserID = actorUserId ?? Guid.Empty,
                EntityType = Truncate(category, 100),
                EntityID = auditEventId ?? Guid.Empty,
                Action = Truncate(action, 50)
            };

            _db.Logs.Add(entry);
            await _db.SaveChangesAsync(cancellationToken);
        }

        public async Task<(CheckoutAuditEvent? AuditEvent, string? Payload)> DecryptPayloadForAdminAsync(
            Guid auditEventId,
            Guid adminUserId,
            string? sourceIp,
            bool revealPii,
            CancellationToken cancellationToken = default)
        {
            var audit = await _db.CheckoutAuditEvents
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == auditEventId, cancellationToken);

            if (audit is null)
            {
                return (null, null);
            }

            // Req 10.8 / 8.6: registrar a consulta de auditoria (e revelação explícita de PII, se solicitada)
            // de forma imutável ANTES de retornar o conteúdo descriptografado.
            var accessMeta = JsonSerializer.Serialize(new
            {
                gateway = audit.Gateway,
                externalOrderId = audit.ExternalOrderId,
                eventType = audit.EventType,
                sourceIp = sourceIp ?? "unknown",
                revealPii,
                auditEventId = audit.Id
            });

            await RecordDiagnosticAsync(
                category: revealPii ? CategoryAuditPiiReveal : CategoryAuditPayloadRead,
                externalOrderId: audit.ExternalOrderId,
                auditEventId: audit.Id,
                action: revealPii ? "RevealPayload" : "ReadPayload",
                status: "authorized",
                message: revealPii
                    ? $"Admin revelou payload bruto (sem máscara) do evento {audit.Id}"
                    : $"Admin consultou payload mascarado do evento {audit.Id}",
                logLevel: "Info",
                detailsJson: accessMeta,
                actorUserId: adminUserId,
                cancellationToken: cancellationToken);

            _logger.LogInformation(
                "Auditoria de leitura de payload: AuditEventId={AuditEventId}, AdminUserId={AdminUserId}, RevealPii={RevealPii}",
                audit.Id, adminUserId, revealPii);

            var plainJson = _protector.UnprotectToString(audit.EncryptedPayload);
            var payloadToReturn = revealPii
                ? plainJson
                : CheckoutAuditFieldAllowlist.ApplyAllowlist(plainJson);

            return (audit, payloadToReturn);
        }

        public byte[] DecryptPayloadForInternalProcessing(CheckoutAuditEvent auditEvent)
        {
            ArgumentNullException.ThrowIfNull(auditEvent);
            return _protector.Unprotect(auditEvent.EncryptedPayload);
        }

        public async Task<List<Log>> GetDiagnosticsByOrderIdAsync(
            string externalOrderId,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(externalOrderId))
                return new List<Log>();

            var prefix = $"[{externalOrderId.Trim()}]";
            return await _db.Logs
                .AsNoTracking()
                .Where(l => l.Source == LogSource && l.Message.StartsWith(prefix))
                .OrderBy(l => l.CreatedAt)
                .ToListAsync(cancellationToken);
        }

        private static string Truncate(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
                return value;
            return value[..maxLength];
        }
    }
}
