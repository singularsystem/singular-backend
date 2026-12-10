using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;

namespace SingularSystem.Controllers.Integrations
{
    public sealed record CheckoutAuditEventListItemDto(
        Guid Id,
        string Gateway,
        string ExternalOrderId,
        string EventType,
        string ReceivedAtUtc,
        string? SourceIp,
        string Result,
        string ProcessingStatus,
        string? HangfireJobId,
        DateTime? ProcessedAtUtc,
        string? FailureReason,
        IReadOnlyList<CheckoutDiagnosticEntryDto> Diagnostics);

    public sealed record CheckoutDiagnosticEntryDto(
        Guid Id,
        DateTime TimestampUtc,
        string Category,
        string Action,
        string LogLevel,
        string Message);

    public sealed record CheckoutAuditEventsPageDto(
        int Page,
        int PageSize,
        int TotalCount,
        IReadOnlyList<CheckoutAuditEventListItemDto> Items);

    public sealed record CheckoutPayloadResponseDto(
        Guid AuditEventId,
        string Gateway,
        string ExternalOrderId,
        string EventType,
        bool PiiRevealed,
        string Payload);

    public sealed record ChainItemStatusDto(
        bool Exists,
        DateTime? TimestampUtc,
        string? MissingReason,
        object? Data);

    public sealed record CheckoutCorrelationChainDto(
        string ExternalOrderId,
        ChainItemStatusDto ReceivedEvent,
        ChainItemStatusDto IdempotencyRecord,
        ChainItemStatusDto ProvisioningJob,
        ChainItemStatusDto ProvisionedAccount,
        ChainItemStatusDto TransactionalEmail,
        IReadOnlyList<CheckoutTimelineEntryDto> Timeline);

    public sealed record CheckoutTimelineEntryDto(
        string Stage,
        DateTime TimestampUtc,
        string Summary);

    /// <summary>
    /// Painel administrativo de auditoria de checkout (API-only — Req 8.1–8.10, 9.5, 10.2, 10.6–10.8).
    /// - Restrito estritamente à role <c>Admin</c> (<c>[Authorize(Roles = "Admin")]</c>).
    /// - Nunca referencia <c>ProcessedWebhookEvents</c> (isolamento na camada de dados — Req 8.10).
    /// - Não expõe nenhuma rota de edição ou exclusão sobre registros de auditoria (Req 10.2).
    /// </summary>
    [Route("api/v1/admin/checkout/events")]
    [ApiController]
    [Authorize(Roles = "Admin")]
    public sealed class CheckoutAuditController : ControllerBase
    {
        public const int DefaultPageSize = 50;
        public const int MaxPageSize = 50;

        private static readonly HashSet<string> ValidStatusFilters = new(StringComparer.OrdinalIgnoreCase)
        {
            CheckoutAuditEvent.ResultAceito,
            CheckoutAuditEvent.ResultRejeitado,
            CheckoutAuditEvent.ResultDuplicado,
            CheckoutAuditEvent.ResultNaoMapeado,
            "processado",
            "falha"
        };

        private readonly AppDbContext _db;
        private readonly ICheckoutAuditTrailService _auditTrail;
        private readonly ICheckoutJobScheduler _jobScheduler;

        public CheckoutAuditController(
            AppDbContext db,
            ICheckoutAuditTrailService auditTrail,
            ICheckoutJobScheduler jobScheduler)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _auditTrail = auditTrail ?? throw new ArgumentNullException(nameof(auditTrail));
            _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
        }

        /// <summary>
        /// Lista eventos de checkout recebidos com filtros, paginação (default 50, máx 50) e ordenação por timestamp UTC decrescente
        /// (Req 8.1, 8.5, 8.7, 8.8, 8.9, 8.10).
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> ListEvents(
            [FromQuery] DateTime? fromUtc = null,
            [FromQuery] DateTime? toUtc = null,
            [FromQuery] string? gateway = null,
            [FromQuery] string? externalOrderId = null,
            [FromQuery] string? status = null,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = DefaultPageSize,
            CancellationToken cancellationToken = default)
        {
            if (page < 1)
            {
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Parâmetro inválido: 'page' deve ser maior ou igual a 1.",
                    Data = new { invalidParameter = "page" }
                });
            }

            if (pageSize < 1 || pageSize > MaxPageSize)
            {
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = $"Parâmetro inválido: 'pageSize' deve estar entre 1 e {MaxPageSize}.",
                    Data = new { invalidParameter = "pageSize" }
                });
            }

            if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value > toUtc.Value)
            {
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Parâmetro inválido: 'fromUtc' não pode ser posterior a 'toUtc'.",
                    Data = new { invalidParameter = "fromUtc" }
                });
            }

            string? normalizedStatus = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                normalizedStatus = status.Trim().ToLowerInvariant();
                if (!ValidStatusFilters.Contains(normalizedStatus))
                {
                    return BadRequest(new ApiResponse<object>
                    {
                        Success = false,
                        Message = $"Parâmetro inválido: 'status' ('{status}') não reconhecido.",
                        Data = new { invalidParameter = "status" }
                    });
                }
            }

            IQueryable<CheckoutAuditEvent> query = _db.CheckoutAuditEvents.AsNoTracking();

            if (fromUtc.HasValue)
            {
                query = query.Where(e => e.ReceivedAtUtc >= fromUtc.Value);
            }

            if (toUtc.HasValue)
            {
                query = query.Where(e => e.ReceivedAtUtc <= toUtc.Value);
            }

            if (!string.IsNullOrWhiteSpace(gateway))
            {
                var gw = gateway.Trim();
                query = query.Where(e => e.Gateway == gw);
            }

            if (!string.IsNullOrWhiteSpace(externalOrderId))
            {
                var oid = externalOrderId.Trim();
                query = query.Where(e => e.ExternalOrderId == oid);
            }

            if (normalizedStatus is CheckoutAuditEvent.ResultAceito
                or CheckoutAuditEvent.ResultRejeitado
                or CheckoutAuditEvent.ResultDuplicado
                or CheckoutAuditEvent.ResultNaoMapeado)
            {
                query = query.Where(e => e.Result == normalizedStatus);
            }
            else if (normalizedStatus == "processado")
            {
                query = query.Where(e =>
                    e.Result == CheckoutAuditEvent.ResultAceito &&
                    _db.ProcessedCheckoutEvents.Any(p =>
                        p.Gateway == e.Gateway &&
                        p.ExternalOrderId == e.ExternalOrderId &&
                        p.EventType == e.EventType));
            }
            else if (normalizedStatus == "falha")
            {
                query = query.Where(e =>
                    _db.Logs.Any(l =>
                        l.Source == CheckoutAuditTrailService.LogSource &&
                        l.EntityID == e.Id &&
                        (l.EntityType == CheckoutAuditTrailService.CategoryJobTerminalFailure ||
                         l.EntityType == CheckoutAuditTrailService.CategoryEmailTerminalFailure)));
            }

            var totalCount = await query.CountAsync(cancellationToken);

            var events = await query
                .OrderByDescending(e => e.ReceivedAtUtc)
                .ThenByDescending(e => e.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            var orderIds = events.Select(e => e.ExternalOrderId).Distinct().ToList();
            var eventIds = events.Select(e => e.Id).ToList();

            var processedList = orderIds.Count == 0
                ? new List<ProcessedCheckoutEvent>()
                : await _db.ProcessedCheckoutEvents
                    .AsNoTracking()
                    .Where(p => orderIds.Contains(p.ExternalOrderId))
                    .ToListAsync(cancellationToken);

            var logs = eventIds.Count == 0
                ? new List<Log>()
                : await _db.Logs
                    .AsNoTracking()
                    .Where(l => l.Source == CheckoutAuditTrailService.LogSource && eventIds.Contains(l.EntityID))
                    .OrderBy(l => l.CreatedAt)
                    .ToListAsync(cancellationToken);

            var items = events.Select(e =>
            {
                var processed = processedList.FirstOrDefault(p =>
                    p.Gateway == e.Gateway &&
                    p.ExternalOrderId == e.ExternalOrderId &&
                    p.EventType == e.EventType);

                var eventLogs = logs
                    .Where(l => l.EntityID == e.Id)
                    .Select(l => new CheckoutDiagnosticEntryDto(
                        l.ID,
                        l.CreatedAt,
                        l.EntityType,
                        l.Action,
                        l.LogLevel,
                        l.Message))
                    .ToList();

                var hasTerminalFailure = eventLogs.Any(l =>
                    l.Category == CheckoutAuditTrailService.CategoryJobTerminalFailure ||
                    l.Category == CheckoutAuditTrailService.CategoryEmailTerminalFailure);

                var processingStatus = e.Result switch
                {
                    CheckoutAuditEvent.ResultRejeitado => "rejeitado",
                    CheckoutAuditEvent.ResultDuplicado => "duplicado",
                    CheckoutAuditEvent.ResultNaoMapeado => "nao-mapeado",
                    _ when hasTerminalFailure && processed is null => "falha",
                    _ when processed is not null => "processado",
                    _ => "aceito"
                };

                var failureReason = e.FailureReason
                    ?? eventLogs.LastOrDefault(l =>
                        l.Category == CheckoutAuditTrailService.CategoryJobTerminalFailure ||
                        l.Category == CheckoutAuditTrailService.CategoryEmailTerminalFailure)?.Message;

                return new CheckoutAuditEventListItemDto(
                    Id: e.Id,
                    Gateway: e.Gateway,
                    ExternalOrderId: e.ExternalOrderId,
                    EventType: e.EventType,
                    ReceivedAtUtc: e.ReceivedAtUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                    SourceIp: e.SourceIp,
                    Result: e.Result,
                    ProcessingStatus: processingStatus,
                    HangfireJobId: e.HangfireJobId ?? processed?.HangfireJobId,
                    ProcessedAtUtc: processed?.ProcessedAtUtc ?? e.ProcessedAtUtc,
                    FailureReason: failureReason,
                    Diagnostics: eventLogs);
            }).ToList();

            var pageResult = new CheckoutAuditEventsPageDto(page, pageSize, totalCount, items);
            return Ok(new ApiResponse<CheckoutAuditEventsPageDto>
            {
                Success = true,
                Message = "Eventos de checkout recuperados com sucesso.",
                Data = pageResult
            });
        }

        /// <summary>
        /// Retorna o payload bruto descriptografado exclusivamente para administrador autorizado (Req 8.3, 8.4, 8.6, 10.8).
        /// PII mascarado por padrão (email 2 chars + ***@domínio; nome primeiro + iniciais); <c>?reveal=true</c> revela
        /// o conteúdo original e registra a revelação em log de auditoria imutável.
        /// </summary>
        [HttpGet("{id:guid}/payload")]
        public async Task<IActionResult> GetEventPayload(
            Guid id,
            [FromQuery] bool reveal = false,
            CancellationToken cancellationToken = default)
        {
            var adminIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var adminUserId = Guid.TryParse(adminIdStr, out var parsedAdmin) ? parsedAdmin : Guid.Empty;
            var sourceIp = HttpContext?.Connection?.RemoteIpAddress?.ToString();

            var (auditEvent, payload) = await _auditTrail.DecryptPayloadForAdminAsync(
                id,
                adminUserId,
                sourceIp,
                reveal,
                cancellationToken);

            if (auditEvent is null || payload is null)
            {
                return NotFound(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Evento de auditoria não encontrado."
                });
            }

            return Ok(new ApiResponse<CheckoutPayloadResponseDto>
            {
                Success = true,
                Message = reveal
                    ? "Payload descriptografado (PII revelado com auditoria registrada)."
                    : "Payload descriptografado com mascaramento de PII.",
                Data = new CheckoutPayloadResponseDto(
                    auditEvent.Id,
                    auditEvent.Gateway,
                    auditEvent.ExternalOrderId,
                    auditEvent.EventType,
                    reveal,
                    payload)
            });
        }

        /// <summary>
        /// Retorna a cadeia correlacionada completa para um <c>ExternalOrderId</c> em uma única resposta,
        /// ordenada por timestamp UTC crescente, indicando explicitamente eventuais itens ausentes (Req 10.6, 10.7).
        /// </summary>
        [HttpGet("{externalOrderId}/chain")]
        public async Task<IActionResult> GetCorrelationChain(
            string externalOrderId,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(externalOrderId))
            {
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Parâmetro inválido: 'externalOrderId' é obrigatório.",
                    Data = new { invalidParameter = "externalOrderId" }
                });
            }

            var orderId = externalOrderId.Trim();
            var timeline = new List<CheckoutTimelineEntryDto>();

            var auditEvents = await _db.CheckoutAuditEvents
                .AsNoTracking()
                .Where(e => e.ExternalOrderId == orderId)
                .OrderBy(e => e.ReceivedAtUtc)
                .ToListAsync(cancellationToken);

            var processedRecords = await _db.ProcessedCheckoutEvents
                .AsNoTracking()
                .Where(p => p.ExternalOrderId == orderId)
                .OrderBy(p => p.ProcessedAtUtc)
                .ToListAsync(cancellationToken);

            var diagnostics = await _auditTrail.GetDiagnosticsByOrderIdAsync(orderId, cancellationToken);

            // 1. Evento recebido
            var primaryAudit = auditEvents.FirstOrDefault();
            ChainItemStatusDto receivedItem;
            if (primaryAudit is not null)
            {
                receivedItem = new ChainItemStatusDto(
                    Exists: true,
                    TimestampUtc: primaryAudit.ReceivedAtUtc,
                    MissingReason: null,
                    Data: auditEvents.Select(a => new
                    {
                        a.Id,
                        a.Gateway,
                        a.ExternalOrderId,
                        a.EventType,
                        receivedAtUtc = a.ReceivedAtUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                        a.SourceIp,
                        a.Result
                    }).ToList());

                foreach (var a in auditEvents)
                {
                    timeline.Add(new CheckoutTimelineEntryDto(
                        "received_event",
                        a.ReceivedAtUtc,
                        $"Evento {a.EventType} recebido via {a.Gateway} (resultado: {a.Result})."));
                }
            }
            else
            {
                receivedItem = new ChainItemStatusDto(
                    Exists: false,
                    TimestampUtc: null,
                    MissingReason: "Nenhum evento de recepção localizado para o ExternalOrderId informado.",
                    Data: null);
            }

            // 2. Registro de idempotência
            var primaryProcessed = processedRecords.FirstOrDefault();
            ChainItemStatusDto idempotencyItem;
            if (primaryProcessed is not null)
            {
                idempotencyItem = new ChainItemStatusDto(
                    Exists: true,
                    TimestampUtc: primaryProcessed.ProcessedAtUtc,
                    MissingReason: null,
                    Data: processedRecords.Select(p => new
                    {
                        p.Id,
                        p.Gateway,
                        p.ExternalOrderId,
                        p.EventType,
                        p.ProcessedAtUtc,
                        p.HangfireJobId,
                        p.TenantId,
                        p.ProvisionedUserId
                    }).ToList());

                foreach (var p in processedRecords)
                {
                    timeline.Add(new CheckoutTimelineEntryDto(
                        "idempotency_record",
                        p.ProcessedAtUtc,
                        $"Registro de idempotência commitado para {p.EventType}."));
                }
            }
            else
            {
                idempotencyItem = new ChainItemStatusDto(
                    Exists: false,
                    TimestampUtc: null,
                    MissingReason: "Nenhum registro de idempotência commitado para este ExternalOrderId.",
                    Data: null);
            }

            // 3. Job de provisionamento (com estado)
            var jobLogs = diagnostics
                .Where(l => l.EntityType is CheckoutAuditTrailService.CategoryJobEnqueued
                    or CheckoutAuditTrailService.CategoryEnqueueFailed
                    or CheckoutAuditTrailService.CategoryJobExecution
                    or CheckoutAuditTrailService.CategoryJobTerminalFailure
                    or CheckoutAuditTrailService.CategoryReconcile
                    or CheckoutAuditTrailService.CategoryReprocess)
                .OrderBy(l => l.CreatedAt)
                .ToList();

            ChainItemStatusDto jobItem;
            if (jobLogs.Count > 0)
            {
                var lastJobLog = jobLogs[^1];
                var jobState = lastJobLog.EntityType switch
                {
                    CheckoutAuditTrailService.CategoryJobTerminalFailure => "terminal_failure",
                    CheckoutAuditTrailService.CategoryEnqueueFailed => "pending_reconcile",
                    CheckoutAuditTrailService.CategoryJobExecution when lastJobLog.Message.Contains("sucesso") => "completed",
                    _ => "in_progress_or_enqueued"
                };

                jobItem = new ChainItemStatusDto(
                    Exists: true,
                    TimestampUtc: lastJobLog.CreatedAt,
                    MissingReason: null,
                    Data: new
                    {
                        state = jobState,
                        hangfireJobId = primaryAudit?.HangfireJobId ?? primaryProcessed?.HangfireJobId,
                        logs = jobLogs.Select(l => new
                        {
                            l.ID,
                            timestampUtc = l.CreatedAt,
                            l.EntityType,
                            l.Action,
                            l.LogLevel,
                            l.Message
                        }).ToList()
                    });

                foreach (var jl in jobLogs)
                {
                    timeline.Add(new CheckoutTimelineEntryDto("provisioning_job", jl.CreatedAt, jl.Message));
                }
            }
            else
            {
                jobItem = new ChainItemStatusDto(
                    Exists: false,
                    TimestampUtc: null,
                    MissingReason: "Nenhum job de provisionamento registrado para este ExternalOrderId.",
                    Data: null);
            }

            // 4. Usuário / Assinatura criados ou atualizados
            var subscription = await _db.PlanSubscriptions
                .AsNoTracking()
                .Where(s => s.ExternalPaymentId == orderId ||
                            (primaryProcessed != null && primaryProcessed.TenantId != null && s.TenantId == primaryProcessed.TenantId))
                .OrderByDescending(s => s.UpdatedAt ?? s.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);

            ApplicationUser? user = null;
            if (primaryProcessed?.ProvisionedUserId is not null)
            {
                user = await _db.Users
                    .AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Id == primaryProcessed.ProvisionedUserId, cancellationToken);
            }
            else if (subscription is not null)
            {
                user = await _db.Users
                    .AsNoTracking()
                    .FirstOrDefaultAsync(u => u.TenantId == subscription.TenantId || u.Id == subscription.TenantId, cancellationToken);
            }

            ChainItemStatusDto accountItem;
            if (user is not null || subscription is not null)
            {
                var ts = subscription?.UpdatedAt ?? subscription?.CreatedAt ?? user!.CreatedAt;
                accountItem = new ChainItemStatusDto(
                    Exists: true,
                    TimestampUtc: ts,
                    MissingReason: null,
                    Data: new
                    {
                        user = user is null ? null : new
                        {
                            user.Id,
                            email = CheckoutPiiMasker.MaskEmail(user.Email),
                            fullName = CheckoutPiiMasker.MaskFullName(user.FullName),
                            user.TenantId,
                            user.MustChangePassword,
                            user.CreatedAt
                        },
                        subscription = subscription is null ? null : new
                        {
                            subscription.ID,
                            subscription.TenantId,
                            planType = subscription.PlanType.ToString(),
                            status = subscription.Status.ToString(),
                            subscription.QuotaDocuments,
                            subscription.MaxUsers,
                            subscription.ExternalPaymentId,
                            subscription.StartDate,
                            subscription.EndDate
                        }
                    });

                timeline.Add(new CheckoutTimelineEntryDto(
                    "provisioned_account",
                    ts,
                    $"Conta/assinatura vinculada (Status={subscription?.Status.ToString() ?? "N/A"})."));
            }
            else
            {
                accountItem = new ChainItemStatusDto(
                    Exists: false,
                    TimestampUtc: null,
                    MissingReason: "Nenhum usuário ou assinatura localizado para este ExternalOrderId.",
                    Data: null);
            }

            // 5. E-mail disparado (com status de entrega da última tentativa)
            var emailLogs = diagnostics
                .Where(l => l.EntityType is CheckoutAuditTrailService.CategoryEmailDispatch
                    or CheckoutAuditTrailService.CategoryEmailTerminalFailure)
                .OrderBy(l => l.CreatedAt)
                .ToList();

            ChainItemStatusDto emailItem;
            if (emailLogs.Count > 0)
            {
                var lastEmailLog = emailLogs[^1];
                var deliveryStatus = lastEmailLog.EntityType == CheckoutAuditTrailService.CategoryEmailTerminalFailure
                    ? "terminal_failure"
                    : (lastEmailLog.Message.Contains("sucesso") ? "sent" : "retrying");

                emailItem = new ChainItemStatusDto(
                    Exists: true,
                    TimestampUtc: lastEmailLog.CreatedAt,
                    MissingReason: null,
                    Data: new
                    {
                        lastAttemptStatus = deliveryStatus,
                        totalLogEntries = emailLogs.Count,
                        lastMessage = lastEmailLog.Message,
                        attempts = emailLogs.Select(l => new
                        {
                            l.ID,
                            timestampUtc = l.CreatedAt,
                            l.EntityType,
                            l.LogLevel,
                            l.Message
                        }).ToList()
                    });

                foreach (var el in emailLogs)
                {
                    timeline.Add(new CheckoutTimelineEntryDto("transactional_email", el.CreatedAt, el.Message));
                }
            }
            else
            {
                emailItem = new ChainItemStatusDto(
                    Exists: false,
                    TimestampUtc: null,
                    MissingReason: "Nenhum disparo de e-mail transacional registrado para este ExternalOrderId.",
                    Data: null);
            }

            var orderedTimeline = timeline
                .OrderBy(t => t.TimestampUtc)
                .ToList();

            var chain = new CheckoutCorrelationChainDto(
                ExternalOrderId: orderId,
                ReceivedEvent: receivedItem,
                IdempotencyRecord: idempotencyItem,
                ProvisioningJob: jobItem,
                ProvisionedAccount: accountItem,
                TransactionalEmail: emailItem,
                Timeline: orderedTimeline);

            return Ok(new ApiResponse<CheckoutCorrelationChainDto>
            {
                Success = true,
                Message = "Cadeia de correlação de auditoria recuperada com sucesso.",
                Data = chain
            });
        }

        /// <summary>
        /// Reprocessamento manual de evento de checkout em falha terminante (Req 9.5, Task 11.2),
        /// respeitando a idempotência da Fase 2 e preservando a imutabilidade dos registros de auditoria.
        /// </summary>
        [HttpPost("{id:guid}/reprocess")]
        public async Task<IActionResult> ReprocessEvent(
            Guid id,
            CancellationToken cancellationToken = default)
        {
            var auditEvent = await _db.CheckoutAuditEvents
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);

            if (auditEvent is null)
            {
                return NotFound(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Evento de auditoria não encontrado."
                });
            }

            var alreadyProcessed = await _db.ProcessedCheckoutEvents
                .AsNoTracking()
                .AnyAsync(
                    p => p.Gateway == auditEvent.Gateway
                      && p.ExternalOrderId == auditEvent.ExternalOrderId
                      && p.EventType == auditEvent.EventType,
                    cancellationToken);

            if (alreadyProcessed)
            {
                return Ok(new ApiResponse<object>
                {
                    Success = true,
                    Message = "Evento já foi processado com sucesso (idempotência preservada)."
                });
            }

            var key = new CheckoutIdempotencyKey(auditEvent.Gateway, auditEvent.ExternalOrderId, auditEvent.EventType);
            var jobId = _jobScheduler.EnqueueProcessEvent(auditEvent.Id, key);

            var adminIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var adminUserId = Guid.TryParse(adminIdStr, out var parsedAdmin) ? parsedAdmin : Guid.Empty;

            await _auditTrail.RecordDiagnosticAsync(
                category: CheckoutAuditTrailService.CategoryReprocess,
                externalOrderId: auditEvent.ExternalOrderId,
                auditEventId: auditEvent.Id,
                action: "ManualReprocess",
                status: "re_enqueued",
                message: $"Reprocessamento manual enfileirado por admin (JobId={jobId}).",
                logLevel: "Info",
                actorUserId: adminUserId,
                cancellationToken: cancellationToken);

            return Ok(new ApiResponse<object>
            {
                Success = true,
                Message = "Evento enfileirado para reprocessamento manual.",
                Data = new { auditEventId = auditEvent.Id, jobId }
            });
        }
    }
}
