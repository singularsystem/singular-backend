using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;

namespace SingularSystem.Controllers.Integrations
{
    /// <summary>
    /// Endpoint público receptor de webhooks de checkout (Fase 1 — fast-ack &lt; 800ms).
    /// Rota: <c>POST /api/v1/integrations/checkout/webhook</c>.
    /// Sem <c>[Authorize]</c>: autenticado por HMAC (Req 1.1–1.8, 2.1–2.9, 7.1–7.8).
    /// Nenhuma etapa de provisionamento, transição de status ou envio de e-mail ocorre no ciclo síncrono.
    /// </summary>
    [Route("api/v1/integrations/checkout")]
    [ApiController]
    [AllowAnonymous]
    public sealed class CheckoutWebhookController : ControllerBase
    {
        /// <summary>
        /// Limite máximo do corpo da requisição: 1 MB = 1.048.576 bytes (Req 2.8, 7.8).
        /// </summary>
        public const int MaxPayloadBytes = 1_048_576;

        private readonly ICheckoutGatewayAdapter _adapter;
        private readonly AppDbContext _db;
        private readonly ICheckoutAuditTrailService _auditTrail;
        private readonly ICheckoutJobScheduler _jobScheduler;
        private readonly ILogger<CheckoutWebhookController> _logger;

        public CheckoutWebhookController(
            ICheckoutGatewayAdapter adapter,
            AppDbContext db,
            ICheckoutAuditTrailService auditTrail,
            ICheckoutJobScheduler jobScheduler,
            ILogger<CheckoutWebhookController> logger)
        {
            _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _auditTrail = auditTrail ?? throw new ArgumentNullException(nameof(auditTrail));
            _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        [HttpPost("webhook")]
        [RequestSizeLimit(MaxPayloadBytes + 1024)]
        public async Task<IActionResult> Webhook(CancellationToken cancellationToken)
        {
            var requestId = HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N");
            var sourceIp = HttpContext?.Connection?.RemoteIpAddress?.ToString();

            // 1. Rejeição imediata de corpo > 1 MB (1.048.576 bytes) antes de leitura completa (Req 2.8, 7.8).
            if (Request.ContentLength.HasValue && Request.ContentLength.Value > MaxPayloadBytes)
            {
                _logger.LogWarning(
                    "Webhook checkout rejeitado por tamanho excedido (413). RequestId={RequestId}",
                    requestId);
                return StatusCode(StatusCodes.Status413PayloadTooLarge, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Payload excede o limite máximo permitido de 1 MB."
                });
            }

            // 2. Leitura do corpo bruto com buffering e limite rígido de 1 MB (Req 2.1, 2.8, 2.9).
            var (oversized, rawBody) = await ReadRawBodyWithLimitAsync(Request, MaxPayloadBytes, cancellationToken);
            if (oversized)
            {
                _logger.LogWarning(
                    "Webhook checkout rejeitado por tamanho excedido durante leitura (413). RequestId={RequestId}",
                    requestId);
                return StatusCode(StatusCodes.Status413PayloadTooLarge, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Payload excede o limite máximo permitido de 1 MB."
                });
            }

            // 3. Verificação de segredo configurado (Req 2.6: 401 genérico sem revelar nome da env ou valor).
            if (!_adapter.IsSecretConfigured())
            {
                _logger.LogError(
                    "Webhook checkout rejeitado: erro de configuração de autenticação do gateway. RequestId={RequestId}",
                    requestId);

                await _auditTrail.RecordReceptionAsync(
                    gateway: _adapter.GatewayName,
                    externalOrderId: $"req-{requestId}",
                    eventType: "config_error",
                    sourceIp: sourceIp,
                    result: CheckoutAuditEvent.ResultRejeitado,
                    rawPayload: rawBody,
                    failureReason: "Erro de configuração de autenticação do webhook.",
                    cancellationToken: cancellationToken);

                return Unauthorized(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Erro de configuração na validação da assinatura do webhook."
                });
            }

            // 4. Validação HMAC ANTES de qualquer parsing ou desserialização (Req 2.1, 2.2, 2.3, 2.4).
            if (!_adapter.ValidateSignature(rawBody, Request))
            {
                // Req 2.2: log sanitizado contendo APENAS resultado da validação e identificador da requisição
                // (sem corpo, sem assinatura, sem PII e sem segredo).
                _logger.LogWarning(
                    "Webhook checkout validação HMAC: Resultado=rejeitado RequestId={RequestId}",
                    requestId);

                await _auditTrail.RecordReceptionAsync(
                    gateway: _adapter.GatewayName,
                    externalOrderId: $"req-{requestId}",
                    eventType: "unauthorized",
                    sourceIp: sourceIp,
                    result: CheckoutAuditEvent.ResultRejeitado,
                    rawPayload: rawBody,
                    failureReason: "Assinatura HMAC ausente, malformada ou inválida.",
                    cancellationToken: cancellationToken);

                return Unauthorized(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Assinatura HMAC inválida."
                });
            }

            // 5. Parsing do corpo bruto validado (encaminhado exatamente uma vez, sem reler stream — Req 2.9).
            CheckoutEvent parsedEvent;
            try
            {
                parsedEvent = _adapter.Parse(rawBody);
            }
            catch (JsonException)
            {
                _logger.LogWarning(
                    "Webhook checkout rejeitado: JSON malformado (400). RequestId={RequestId}",
                    requestId);

                await _auditTrail.RecordReceptionAsync(
                    gateway: _adapter.GatewayName,
                    externalOrderId: $"req-{requestId}",
                    eventType: "malformed_json",
                    sourceIp: sourceIp,
                    result: CheckoutAuditEvent.ResultRejeitado,
                    rawPayload: rawBody,
                    failureReason: "Corpo JSON malformado.",
                    cancellationToken: cancellationToken);

                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Corpo JSON malformado."
                });
            }

            var key = _adapter.ExtractIdempotencyKey(parsedEvent);

            // 6. Evento fora da lista fechada → 200 + auditoria "nao-mapeado", sem efeito (Req 1.5).
            if (parsedEvent.EventType == CheckoutEventType.Unknown)
            {
                await _auditTrail.RecordReceptionAsync(
                    gateway: key.Gateway,
                    externalOrderId: string.IsNullOrWhiteSpace(key.ExternalOrderId) ? $"req-{requestId}" : key.ExternalOrderId,
                    eventType: key.EventType,
                    sourceIp: sourceIp,
                    result: CheckoutAuditEvent.ResultNaoMapeado,
                    rawPayload: rawBody,
                    receivedAtUtc: parsedEvent.ReceivedAtUtc,
                    cancellationToken: cancellationToken);

                return Ok(new ApiResponse<object>
                {
                    Success = true,
                    Message = "Evento não mapeado registrado para auditoria."
                });
            }

            if (string.IsNullOrWhiteSpace(key.ExternalOrderId))
            {
                await _auditTrail.RecordReceptionAsync(
                    gateway: key.Gateway,
                    externalOrderId: $"req-{requestId}",
                    eventType: key.EventType,
                    sourceIp: sourceIp,
                    result: CheckoutAuditEvent.ResultRejeitado,
                    rawPayload: rawBody,
                    failureReason: "Identificador do pedido ausente no payload.",
                    receivedAtUtc: parsedEvent.ReceivedAtUtc,
                    cancellationToken: cancellationToken);

                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Identificador do pedido (order_id) ausente."
                });
            }

            // 7. Checagem de idempotência (leitura Fase 1 — Req 1.8, 3.4).
            var alreadyProcessed = await _db.ProcessedCheckoutEvents
                .AsNoTracking()
                .AnyAsync(
                    e => e.Gateway == key.Gateway
                      && e.ExternalOrderId == key.ExternalOrderId
                      && e.EventType == key.EventType,
                    cancellationToken);

            if (alreadyProcessed)
            {
                await _auditTrail.RecordReceptionAsync(
                    gateway: key.Gateway,
                    externalOrderId: key.ExternalOrderId,
                    eventType: key.EventType,
                    sourceIp: sourceIp,
                    result: CheckoutAuditEvent.ResultDuplicado,
                    rawPayload: rawBody,
                    receivedAtUtc: parsedEvent.ReceivedAtUtc,
                    cancellationToken: cancellationToken);

                return Ok(new ApiResponse<object>
                {
                    Success = true,
                    Message = "Evento duplicado ignorado com sucesso."
                });
            }

            // 8. Persistir auditoria de recepção + payload cifrado (retenção garantida antes do enqueue — Req 7.6, 10.1, 10.4).
            var deterministicJobId = CheckoutJobIds.ForEvent(key.Gateway, key.ExternalOrderId, key.EventType);
            CheckoutAuditEvent auditEvent;
            try
            {
                auditEvent = await _auditTrail.RecordReceptionAsync(
                    gateway: key.Gateway,
                    externalOrderId: key.ExternalOrderId,
                    eventType: key.EventType,
                    sourceIp: sourceIp,
                    result: CheckoutAuditEvent.ResultAceito,
                    rawPayload: rawBody,
                    hangfireJobId: deterministicJobId,
                    receivedAtUtc: parsedEvent.ReceivedAtUtc,
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                // Req 7.6: se não conseguiu reter o payload cifrado com segurança, retorna 500 para o gateway reenviar.
                _logger.LogError(ex, "Falha ao reter payload cifrado do webhook. RequestId={RequestId}", requestId);
                return StatusCode(StatusCodes.Status500InternalServerError, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Falha interna ao registrar evento de checkout."
                });
            }

            // 9. Enfileirar job Hangfire (Fase 2) — fast-ack sem provisionamento ou e-mail síncrono (Req 7.1, 7.2, 7.6).
            try
            {
                var enqueuedId = _jobScheduler.EnqueueProcessEvent(auditEvent.Id, key);
                await _auditTrail.RecordDiagnosticAsync(
                    category: CheckoutAuditTrailService.CategoryJobEnqueued,
                    externalOrderId: key.ExternalOrderId,
                    auditEventId: auditEvent.Id,
                    action: deterministicJobId,
                    status: "enqueued",
                    message: $"Job de checkout enfileirado (JobId={enqueuedId}).",
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                // Req 7.6: payload cifrado JÁ foi retido com segurança; sinaliza pendência em log diagnóstico
                // e responde 200 para que o job recorrente checkout-reconcile re-enfileire a partir do payload retido.
                _logger.LogError(
                    ex,
                    "Falha ao enfileirar job Hangfire; payload cifrado retido para reconciliação. AuditEventId={AuditEventId}",
                    auditEvent.Id);

                await _auditTrail.RecordDiagnosticAsync(
                    category: CheckoutAuditTrailService.CategoryEnqueueFailed,
                    externalOrderId: key.ExternalOrderId,
                    auditEventId: auditEvent.Id,
                    action: deterministicJobId,
                    status: "pending_reconcile",
                    message: $"Falha ao enfileirar job na recepção; pendente de reconciliação ({ex.GetType().Name}).",
                    logLevel: "Error",
                    cancellationToken: cancellationToken);
            }

            return Ok(new ApiResponse<object>
            {
                Success = true,
                Message = "Evento recebido e aceito para processamento assíncrono."
            });
        }

        private static async Task<(bool Oversized, byte[] RawBody)> ReadRawBodyWithLimitAsync(
            HttpRequest request,
            int maxBytes,
            CancellationToken cancellationToken)
        {
            request.EnableBuffering();
            request.Body.Position = 0;

            using var memory = new MemoryStream();
            var buffer = new byte[16 * 1024];
            var totalRead = 0;

            while (true)
            {
                var bytesToRead = Math.Min(buffer.Length, (maxBytes - totalRead) + 1);
                var read = await request.Body.ReadAsync(buffer.AsMemory(0, bytesToRead), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    return (true, Array.Empty<byte>());
                }

                memory.Write(buffer, 0, read);
            }

            request.Body.Position = 0;
            return (false, memory.ToArray());
        }
    }
}
