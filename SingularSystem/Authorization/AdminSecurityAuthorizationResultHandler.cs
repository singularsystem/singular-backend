using System;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SingularSystem.Models;

namespace SingularSystem.Authorization
{
    public sealed class AdminSecurityAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
    {
        public const string SecurityLoggerCategory = "SingularSystem.Security.AdminAuthorization";

        private readonly AuthorizationMiddlewareResultHandler _defaultHandler = new();
        private readonly ILogger _securityLogger;

        public AdminSecurityAuthorizationResultHandler(ILoggerFactory loggerFactory)
        {
            _securityLogger = loggerFactory.CreateLogger(SecurityLoggerCategory);
        }

        public async Task HandleAsync(
            RequestDelegate next,
            HttpContext context,
            AuthorizationPolicy policy,
            PolicyAuthorizationResult authorizeResult)
        {
            var path = context.Request.Path.Value ?? string.Empty;
            if (authorizeResult.Forbidden && IsAdminPanelPath(path))
            {
                var userId = context.User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous";
                var utcNow = DateTime.UtcNow;

                // Req 1.8: registra identificador do usuário, rota e data/hora UTC, sem token nem senha,
                // e sem gravar na trilha AdminAuditEvents.
                _securityLogger.LogWarning(
                    "Acesso negado ao Painel_Admin: UserId={UserId}, Route={Route}, OccurredAtUtc={OccurredAtUtc:O}",
                    userId,
                    path,
                    utcNow);

                // Req 1.3: responde 403 sem revelar a existência do Tenant_Alvo.
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "application/json; charset=utf-8";
                var payload = new ApiResponse<object>
                {
                    Success = false,
                    Message = "Acesso negado.",
                    ErrorCode = "FORBIDDEN"
                };
                await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
                return;
            }

            await _defaultHandler.HandleAsync(next, context, policy, authorizeResult);
        }

        public static bool IsAdminPanelPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            var trimmed = path.Trim('/');
            return trimmed.Equals("api/v1/admin/tenants", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("api/v1/admin/tenants/", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("api/v1/admin/audit", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("api/v1/admin/audit/", StringComparison.OrdinalIgnoreCase);
        }
    }
}
