using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Tenancy;

namespace SingularSystem.Middleware
{
    public sealed class SecurityStatusAuditMiddleware
    {
        private readonly RequestDelegate _next;

        public SecurityStatusAuditMiddleware(RequestDelegate next)
        {
            _next = next ?? throw new ArgumentNullException(nameof(next));
        }

        public async Task InvokeAsync(HttpContext context)
        {
            await _next(context);

            var statusCode = context.Response.StatusCode;
            if ((statusCode != StatusCodes.Status401Unauthorized && statusCode != StatusCodes.Status403Forbidden) ||
                !context.Request.Path.StartsWithSegments("/api"))
            {
                return;
            }

            var auditLogger = context.RequestServices.GetService<ISecurityAuditLogger>();
            if (auditLogger is null)
            {
                return;
            }

            var tenantContext = context.RequestServices.GetService<ITenantContext>();
            var user = context.User;
            var actorUserId = user?.FindFirstValue(ClaimTypes.NameIdentifier) ?? user?.FindFirst("sub")?.Value;
            var roles = user?.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray() ?? Array.Empty<string>();

            await auditLogger.LogAsync(new SecurityAuditEntry(
                EventType: statusCode == StatusCodes.Status401Unauthorized ? "AuthDenied" : "AccessDenied",
                Outcome: "Denied",
                ActorUserId: actorUserId,
                ActorRole: roles.Length > 0 ? string.Join(",", roles) : null,
                TenantId: tenantContext?.TenantId,
                HttpMethod: context.Request.Method,
                Path: context.Request.Path.Value,
                StatusCode: statusCode,
                IpAddress: context.Connection.RemoteIpAddress?.ToString(),
                UserAgent: context.Request.Headers.UserAgent.ToString(),
                CorrelationId: context.TraceIdentifier));
        }
    }
}
