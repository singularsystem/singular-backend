using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Plans;
using SingularSystem.Models;
using SingularSystem.Models.Entities;

namespace SingularSystem.Filters
{
    public sealed class AdminAuditActionFilter : IAsyncResourceFilter, IAsyncActionFilter
    {
        private readonly string _actionName;
        private readonly IAdminAuditService _auditService;
        private readonly ITenantProfessionalConfigService _professionalConfigService;
        private readonly AppDbContext _db;
        private readonly ILogger<AdminAuditActionFilter> _logger;

        public AdminAuditActionFilter(
            string actionName,
            IAdminAuditService auditService,
            ITenantProfessionalConfigService professionalConfigService,
            AppDbContext db,
            ILogger<AdminAuditActionFilter> logger)
        {
            _actionName = actionName ?? throw new ArgumentNullException(nameof(actionName));
            _auditService = auditService ?? throw new ArgumentNullException(nameof(auditService));
            _professionalConfigService = professionalConfigService ?? throw new ArgumentNullException(nameof(professionalConfigService));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            context.HttpContext.Request.EnableBuffering();
            await next();
        }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var reason = await ExtractReasonFromBodyAsync(context.HttpContext.Request);

            string? routeTenantId = context.RouteData.Values.TryGetValue("tenantId", out var tidObj)
                ? tidObj?.ToString()
                : null;
            string? routeEventId = context.RouteData.Values.TryGetValue("id", out var idObj)
                ? idObj?.ToString()
                : null;

            object? beforeState = null;
            if (string.Equals(_actionName, "UpdateProfessionalConfig", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(routeTenantId))
            {
                beforeState = await _professionalConfigService.GetEffectiveAsync(routeTenantId);
            }
            else if (string.Equals(_actionName, "ReprocessCheckoutEvent", StringComparison.Ordinal) &&
                     Guid.TryParse(routeEventId, out var evId))
            {
                var evInfo = await _db.CheckoutAuditEvents
                    .AsNoTracking()
                    .Where(e => e.Id == evId)
                    .Select(e => new { e.Id, e.Gateway, e.ExternalOrderId, e.EventType, e.Result })
                    .FirstOrDefaultAsync(context.HttpContext.RequestAborted);
                beforeState = evInfo;
            }

            var executed = await next();
            if (executed.Exception is not null && !executed.ExceptionHandled)
            {
                return;
            }

            var statusCode = ExtractStatusCode(executed.Result);
            if (statusCode < 200 || statusCode >= 300)
            {
                return;
            }

            var actorUserId = context.HttpContext.User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            var actorEmail = context.HttpContext.User?.FindFirstValue(ClaimTypes.Email)
                ?? context.HttpContext.User?.Identity?.Name
                ?? string.Empty;
            var correlationId = context.HttpContext.TraceIdentifier ?? Guid.NewGuid().ToString("N");

            var targetTenantId = routeTenantId;
            if (string.IsNullOrWhiteSpace(targetTenantId))
            {
                targetTenantId = await ResolveCheckoutTenantOrFallbackAsync(routeEventId, context.HttpContext.RequestAborted);
            }

            object? afterState = ExtractAfterState(executed.Result, routeEventId);

            try
            {
                await _auditService.AppendAndSaveAsync(
                    actorUserId,
                    actorEmail,
                    targetTenantId,
                    _actionName,
                    beforeState,
                    afterState,
                    reason ?? "(não informado)",
                    correlationId,
                    context.HttpContext.RequestAborted);
            }
            catch (Exception ex)
            {
                _logger.LogCritical(
                    ex,
                    "Falha crítica ao gravar AdminAuditEvent pós-operação para Action={Action}, TenantId={TenantId}",
                    _actionName,
                    targetTenantId);

                executed.Result = new ObjectResult(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Operação concluída, mas ocorreu um erro crítico ao registrar a auditoria administrativa.",
                    ErrorCode = "AUDIT_PERSISTENCE_FAILED"
                })
                {
                    StatusCode = StatusCodes.Status500InternalServerError
                };
            }
        }

        private async Task<string> ResolveCheckoutTenantOrFallbackAsync(string? routeEventId, System.Threading.CancellationToken ct)
        {
            if (Guid.TryParse(routeEventId, out var evId))
            {
                var ev = await _db.CheckoutAuditEvents
                    .AsNoTracking()
                    .Where(e => e.Id == evId)
                    .Select(e => new { e.ExternalOrderId })
                    .FirstOrDefaultAsync(ct);

                if (ev is not null)
                {
                    var processedTenant = await _db.ProcessedCheckoutEvents
                        .AsNoTracking()
                        .Where(p => p.ExternalOrderId == ev.ExternalOrderId && p.TenantId != null)
                        .Select(p => p.TenantId)
                        .FirstOrDefaultAsync(ct);

                    if (!string.IsNullOrWhiteSpace(processedTenant))
                    {
                        return processedTenant;
                    }
                }

                return $"checkout:{evId}";
            }

            return "platform";
        }

        private static object? ExtractAfterState(IActionResult? result, string? routeEventId)
        {
            object? value = result switch
            {
                ObjectResult obj => obj.Value,
                JsonResult jr => jr.Value,
                _ => null
            };

            if (value is null)
            {
                return string.IsNullOrWhiteSpace(routeEventId) ? null : new { checkoutEventId = routeEventId };
            }

            var dataProp = value.GetType().GetProperty("Data");
            var messageProp = value.GetType().GetProperty("Message");
            var dataVal = dataProp?.GetValue(value);
            var msgVal = messageProp?.GetValue(value) as string;

            if (!string.IsNullOrWhiteSpace(routeEventId))
            {
                return new { checkoutEventId = routeEventId, message = msgVal, data = dataVal };
            }

            return dataVal ?? value;
        }

        private static int ExtractStatusCode(IActionResult? result)
        {
            return result switch
            {
                ObjectResult obj => obj.StatusCode ?? StatusCodes.Status200OK,
                JsonResult jr => jr.StatusCode ?? StatusCodes.Status200OK,
                StatusCodeResult scr => scr.StatusCode,
                _ => StatusCodes.Status200OK
            };
        }

        private static async Task<string?> ExtractReasonFromBodyAsync(HttpRequest request)
        {
            if (request.Body is null || !request.Body.CanRead)
            {
                return null;
            }

            try
            {
                if (request.Body.CanSeek)
                {
                    request.Body.Position = 0;
                }

                using var reader = new StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                var body = await reader.ReadToEndAsync();

                if (request.Body.CanSeek)
                {
                    request.Body.Position = 0;
                }

                if (string.IsNullOrWhiteSpace(body))
                {
                    return null;
                }

                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "reason", StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString()?.Trim();
                        return string.IsNullOrWhiteSpace(val) ? null : val;
                    }
                }
            }
            catch
            {
                if (request.Body.CanSeek)
                {
                    request.Body.Position = 0;
                }
            }

            return null;
        }
    }
}
