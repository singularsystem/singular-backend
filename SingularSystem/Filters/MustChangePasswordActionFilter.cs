using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SingularSystem.Models;
using SingularSystem.Models.Entities;

namespace SingularSystem.Filters
{
    public sealed class MustChangePasswordActionFilter : IAsyncActionFilter
    {
        private static readonly HashSet<string> ExemptRouteTemplates = new(StringComparer.OrdinalIgnoreCase)
        {
            "api/v1/users/reset-password",
            "api/v1/users/logout",
            "api/v1/users/me"
        };

        private readonly UserManager<ApplicationUser> _userManager;

        public MustChangePasswordActionFilter(UserManager<ApplicationUser> userManager)
        {
            _userManager = userManager;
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
            if (template != null && ExemptRouteTemplates.Contains(template))
            {
                await next();
                return;
            }

            var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId))
            {
                await next();
                return;
            }

            var user = await _userManager.FindByIdAsync(userId);
            if (user?.MustChangePassword == true)
            {
                context.Result = new ObjectResult(new ApiResponse<object>
                {
                    Success = false,
                    ErrorCode = "MUST_CHANGE_PASSWORD",
                    Message = "É obrigatório alterar sua senha no primeiro acesso antes de continuar."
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
