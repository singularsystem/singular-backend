using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Models;
using SingularSystem.Models.Entities;

namespace SingularSystem.Filters
{
    public sealed class TermsAcceptanceActionFilter : IAsyncActionFilter
    {
        public const string DefaultTermKey = "AEE_TERMO_RESPONSABILIDADE";
        public const string TermsNotAcceptedErrorCode = "TERMS_NOT_ACCEPTED";

        private static readonly string[] ExemptPrefixes =
        {
            "api/v1/terms",
            "api/v1/users/me",
            "api/v1/users/logout",
            "api/v1/users/reset-password",
            "api/v1/users/resend-first-access",
            "api/v1/users/mfa",
            "api/v1/integrations/checkout",
            "api/v1/necksign/webhook",
            "api/v1/ibge",
            "api/v1/public"
        };

        private readonly AppDbContext _db;

        public TermsAcceptanceActionFilter(AppDbContext db)
        {
            _db = db;
        }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var principal = context.HttpContext.User;
            if (principal?.Identity?.IsAuthenticated != true)
            {
                await next();
                return;
            }

            var template = context.ActionDescriptor.AttributeRouteInfo?.Template?.Trim('/');
            if (!string.IsNullOrEmpty(template))
            {
                if (ExemptPrefixes.Any(prefix =>
                    template.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                    template.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)))
                {
                    await next();
                    return;
                }

                if (principal.IsInRole("Admin") &&
                    (template.Equals("api/v1/admin", StringComparison.OrdinalIgnoreCase) ||
                     template.StartsWith("api/v1/admin/", StringComparison.OrdinalIgnoreCase) ||
                     template.Equals("api/v1/neckbook/admin", StringComparison.OrdinalIgnoreCase) ||
                     template.StartsWith("api/v1/neckbook/admin/", StringComparison.OrdinalIgnoreCase)))
                {
                    await next();
                    return;
                }
            }

            var userIdStr = principal.FindFirst("sub")?.Value
                            ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!Guid.TryParse(userIdStr, out var userId))
            {
                await next();
                return;
            }

            var activeTerm = await _db.Set<Term>()
                .AsNoTracking()
                .Where(t => t.Key == DefaultTermKey && t.IsActive)
                .OrderByDescending(t => t.PublishedAt)
                .FirstOrDefaultAsync();

            if (activeTerm is null)
            {
                await next();
                return;
            }

            var accepted = await _db.Set<UserTermAcceptance>()
                .AsNoTracking()
                .AnyAsync(a => a.UserId == userId && a.TermId == activeTerm.Id);

            if (!accepted)
            {
                context.Result = new ObjectResult(new ApiResponse<object>
                {
                    Success = false,
                    ErrorCode = TermsNotAcceptedErrorCode,
                    Message = "É obrigatório aceitar o Termo de Responsabilidade e Uso vigente antes de continuar."
                })
                {
                    StatusCode = StatusCodes.Status403Forbidden
                };
                return;
            }

            await next();
        }
    }
}
