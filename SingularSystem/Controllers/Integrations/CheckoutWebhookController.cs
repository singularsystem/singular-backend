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
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;

namespace SingularSystem.Controllers.Integrations
{
    /// <summary>
    /// Endpoint público receptor de webhooks de checkout (Fase 1 — fast-ack &lt; 800ms).
    /// Rotas:
    /// - <c>POST /api/v1/integrations/checkout/webhook</c> (Kiwify)
    /// - <c>POST /api/v1/integrations/checkout/webhook/greenn</c> (Greenn)
    /// Sem <c>[Authorize]</c>: autenticado pelo mecanismo do gateway correspondente (HMAC Kiwify / X-Webhook-Token Greenn).
    /// Nenhuma etapa de provisionamento, transição de status ou envio de e-mail ocorre no ciclo síncrono.
    /// </summary>
    [Route("api/v1/integrations/checkout")]
    [ApiController]
    [AllowAnonymous]
    public sealed class CheckoutWebhookController : ControllerBase
    {
        /// <summary>
        /// Limite máximo do corpo da requisição: 1 MB = 1.048.576 bytes (Req 2.8, 7.8, 12.2).
        /// </summary>
        public const int MaxPayloadBytes = 1_048_576;

        public const string GenericUnauthorizedMessage = "Não autorizado.";

        private readonly ICheckoutGatewayAdapterSelector _adapterSelector;
        private readonly AppDbContext _db;
        private readonly ICheckoutAuditTrailService _auditTrail;
        private readonly ICheckoutJobScheduler _jobScheduler;
        private readonly ILogger<CheckoutWebhookController> _logger;
        private readonly IOptionsMonitor<CheckoutOptions>? _optionsMonitor;

        public CheckoutWebhookController(
            ICheckoutGatewayAdapterSelector adapterSelector,
            AppDbContext db,
            ICheckoutAuditTrailService auditTrail,
            ICheckoutJobScheduler jobScheduler,
            ILogger<CheckoutWebhookController> logger,
            IOptionsMonitor<CheckoutOptions>? optionsMonitor = null)
        {
            _adapterSelector = adapterSelector ?? throw new ArgumentNullException(nameof(adapterSelector));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _auditTrail = auditTrail ?? throw new ArgumentNullException(nameof(auditTrail));
            _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _optionsMonitor = optionsMonitor;
        }

        [HttpPost("webhook")]
        [RequestSizeLimit(MaxPayloadBytes + 1024)]
        public Task<IActionResult> Webhook(CancellationToken cancellationToken)
        {
            var options = _optionsMonitor?.CurrentValue ?? new CheckoutOptions();
            var enabled = options.Kiwify?.Enabled ?? true;
            var adapter = _adapterSelector.ResolveForRoute(KiwifyGatewayAdapter.CanonicalGatewayName);
            return ProcessWebhookAsync(adapter, enabled, requireHttps: false, useGenericUnauthorizedBody: false, cancellationToken);
        }

        [HttpPost("webhook/greenn")]
        [RequestSizeLimit(MaxPayloadBytes + 1024)]
        public Task<IActionResult> WebhookGreenn(CancellationToken cancellationToken)
        {
            var options = _optionsMonitor?.CurrentValue ?? new CheckoutOptions();
            var enabled = options.Greenn?.Enabled ?? true;
            var adapter = _adapterSelector.ResolveForRoute(GreennGatewayAdapter.CanonicalGatewayName);
            return ProcessWebhookAsync(adapter, enabled, requireHttps: true, useGenericUnauthorizedBody: true, cancellationToken);
        }

        private async Task<IActionResult> ProcessWebhookAsync(
            ICheckoutGatewayAdapter adapter,
            bool gatewayEnabled,
            bool requireHttps,
            bool useGenericUnauthorizedBody,
            CancellationToken cancellationToken)
        {
            // 0. Gateway desligado: responde HTTP 404 antes de ler o corpo e sem qualquer efeito (Req 5.7, 5.8).
            if (!gatewayEnabled)
            {
                return NotFound();
            }

            var requestId = HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N");
            var sourceIp = HttpContext?.Connection?.RemoteIpAddress?.ToString();

            // 1. Rejeição imediata de corpo > 1 MB (1.048.576 bytes) antes de leitura completa e antes do token (Req 2.8, 7.8, 12.2).
            if (Request.ContentLength.HasValue && Request.ContentLength.Value > MaxPayloadBytes)
            {
                _logger.LogWarning(
                    "Webhook checkout rejeitado por tamanho excedido (413). Gateway={Gateway} RequestId={RequestId}",
                    adapter.GatewayName, requestId);
                return StatusCode(StatusCodes.Status413PayloadTooLarge, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Payload excede o limite máximo permitido de 1 MB."
                });
            }

            // 2. Leitura do corpo bruto com buffering e limite rígido de 1 MB (Req 2.1, 2.8, 2.9, 12.2).
            var (oversized, rawBody) = await ReadRawBodyWithLimitAsync(Request, MaxPayloadBytes, cancellationToken);
            if (oversized)
            {
                _logger.LogWarning(
                    "Webhook checkout rejeitado por tamanho excedido durante leitura (413). Gateway={Gateway} RequestId={RequestId}",
                    adapter.GatewayName, requestId);
                return StatusCode(StatusCodes.Status413PayloadTooLarge, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Payload excede o limite máximo permitido de 1 MB."
                });
            }

            // 2b. Exigência de HTTPS na rota da Greenn (Req 12.1): responde 401 genérico sem detalhes se chegar por HTTP.
            if (requireHttps && !IsHttpsRequest(Request))
            {
                _logger.LogWarning(
                    "Webhook checkout rejeitado por ausência de HTTPS. Gateway={Gateway} RequestId={RequestId}",
                    adapter.GatewayName, requestId);

                return Unauthorized(new ApiResponse<object>
                {
                    Success = false,
                    Message = GenericUnauthorizedMessage
                });
            }

            // 3. Verificação de segredo configurado (Req 2.6: 401 genérico sem revelar nome da env ou valor).
            if (!adapter.IsSecretConfigured())
            {
                _logger.LogError(
                    "Webhook checkout rejeitado: erro de configuração de autenticação do gateway. Gateway={Gateway} RequestId={RequestId}",
                    adapter.GatewayName, requestId);

                await _auditTrail.RecordReceptionAsync(
                    gateway: adapter.GatewayName,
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

            // 4. Validação de autenticação (HMAC Kiwify / X-Webhook-Token Greenn) ANTES de qualquer parsing (Req 2.1–2.8, 12.4).
            if (!adapter.ValidateSignature(rawBody, Request))
            {
                // Req 2.2, 2.7: log sanitizado contendo APENAS resultado da validação e identificador da requisição
                // (sem corpo, sem assinatura/token, sem PII e sem segredo).
                _logger.LogWarning(
                    "Webhook checkout validação de autenticação: Gateway={Gateway} Resultado=rejeitado RequestId={RequestId}",
                    adapter.GatewayName, requestId);

                if (!useGenericUnauthorizedBody)
                {
                    await _auditTrail.RecordReceptionAsync(
                        gateway: adapter.GatewayName,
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

                // Req 2.5, 12.4, Property 19: resposta 401 idêntica e sem detalhes, sem gravar idempotência nem enfileirar job.
                return Unauthorized(new ApiResponse<object>
                {
                    Success = false,
                    Message = GenericUnauthorizedMessage
                });
            }

            // 5. Parsing do corpo bruto validado (encaminhado exatamente uma vez, sem reler stream — Req 2.9).
            CheckoutEvent parsedEvent;
            try
            {
                parsedEvent = adapter.Parse(rawBody);
            }
            catch (JsonException)
            {
                _logger.LogWarning(
                    "Webhook checkout rejeitado: JSON malformado (400). Gateway={Gateway} RequestId={RequestId}",
                    adapter.GatewayName, requestId);

                await _auditTrail.RecordReceptionAsync(
                    gateway: adapter.GatewayName,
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

            var key = adapter.ExtractIdempotencyKey(parsedEvent);

            // 6. Evento fora da lista fechada → 200 + auditoria "nao-mapeado", sem efeito (Req 1.5, 4.10, 4.19).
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

        private static bool IsHttpsRequest(HttpRequest request)
        {
            if (request.IsHttps)
            {
                return true;
            }

            if (request.Headers.TryGetValue("X-Forwarded-Proto", out var protoValues) && protoValues.Count > 0)
            {
                var proto = protoValues.ToString().Split(',')[0].Trim();
                return string.Equals(proto, "https", StringComparison.OrdinalIgnoreCase);
            }

            return false;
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
