using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Tenancy;

namespace SingularSystem.Filters
{
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    public sealed class ClinicalAccessAuditedAttribute : TypeFilterAttribute
    {
        public ClinicalAccessAuditedAttribute(string entityType, string routeIdParam = "id")
            : base(typeof(ClinicalAccessAuditFilter))
        {
            Arguments = new object[] { entityType, routeIdParam };
        }
    }

    public sealed class ClinicalAccessAuditFilter : IAsyncActionFilter
    {
        private readonly string _entityType;
        private readonly string _routeIdParam;
        private readonly ISecurityAuditLogger _auditLogger;
        private readonly ITenantContext? _tenantContext;

        public ClinicalAccessAuditFilter(
            string entityType,
            string routeIdParam,
            ISecurityAuditLogger auditLogger,
            ITenantContext? tenantContext = null)
        {
            _entityType = entityType ?? throw new ArgumentNullException(nameof(entityType));
            _routeIdParam = string.IsNullOrWhiteSpace(routeIdParam) ? "id" : routeIdParam;
            _auditLogger = auditLogger ?? throw new ArgumentNullException(nameof(auditLogger));
            _tenantContext = tenantContext;
        }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var executed = await next();
            if (executed.Exception is not null && !executed.ExceptionHandled)
            {
                return;
            }

            var statusCode = executed.Result switch
            {
                ObjectResult obj => obj.StatusCode ?? StatusCodes.Status200OK,
                JsonResult jr => jr.StatusCode ?? StatusCodes.Status200OK,
                StatusCodeResult scr => scr.StatusCode,
                FileResult => StatusCodes.Status200OK,
                _ => StatusCodes.Status200OK
            };

            if (statusCode < 200 || statusCode >= 300)
            {
                return;
            }

            var user = context.HttpContext.User;
            var actorUserId = user?.FindFirstValue(ClaimTypes.NameIdentifier) ?? user?.FindFirst("sub")?.Value;
            var roles = user?.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray() ?? Array.Empty<string>();
            var isAdmin = roles.Any(r => string.Equals(r, "Admin", StringComparison.OrdinalIgnoreCase));
            var eventType = isAdmin ? "AdminClinicalRead" : "ClinicalAccess";

            string? targetId = null;
            if (context.RouteData.Values.TryGetValue(_routeIdParam, out var routeVal) && routeVal is not null)
            {
                targetId = routeVal.ToString();
            }
            else if (context.ActionArguments.TryGetValue(_routeIdParam, out var argVal) && argVal is not null)
            {
                targetId = argVal.ToString();
            }

            await _auditLogger.LogAsync(new SecurityAuditEntry(
                EventType: eventType,
                Outcome: "Success",
                ActorUserId: actorUserId,
                ActorRole: roles.Length > 0 ? string.Join(",", roles) : null,
                TenantId: _tenantContext?.TenantId,
                TargetEntityType: _entityType,
                TargetEntityId: targetId,
                HttpMethod: context.HttpContext.Request.Method,
                Path: context.HttpContext.Request.Path.Value,
                StatusCode: statusCode,
                IpAddress: context.HttpContext.Connection.RemoteIpAddress?.ToString(),
                UserAgent: context.HttpContext.Request.Headers.UserAgent.ToString(),
                CorrelationId: context.HttpContext.TraceIdentifier),
                context.HttpContext.RequestAborted);
        }
    }
}
