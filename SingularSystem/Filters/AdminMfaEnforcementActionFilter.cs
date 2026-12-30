using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Configuration;
using SingularSystem.Models;
using SingularSystem.Models.Entities;

namespace SingularSystem.Filters
{
    public sealed class AdminMfaEnforcementActionFilter : IAsyncActionFilter
    {
        public const string MfaSetupRequiredErrorCode = "MFA_SETUP_REQUIRED";

        private static readonly string[] ExemptPrefixes =
        {
            "api/v1/users/mfa",
            "api/v1/users/me",
            "api/v1/users/logout",
            "api/v1/users/reset-password",
            "api/v1/terms"
        };

        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IConfiguration _configuration;

        public AdminMfaEnforcementActionFilter(
            UserManager<ApplicationUser> userManager,
            IConfiguration configuration)
        {
            _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
            _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            if (!_configuration.GetValue("Mfa:EnforceAdminMfa", true))
            {
                await next();
                return;
            }

            var principal = context.HttpContext.User;
            if (principal?.Identity?.IsAuthenticated != true || !principal.IsInRole("Admin"))
            {
                await next();
                return;
            }

            var template = context.ActionDescriptor.AttributeRouteInfo?.Template?.Trim('/');
            if (!string.IsNullOrEmpty(template))
            {
                foreach (var prefix in ExemptPrefixes)
                {
                    if (template.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                        template.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        await next();
                        return;
                    }
                }
            }

            var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId))
            {
                await next();
                return;
            }

            var user = await _userManager.FindByIdAsync(userId);
            if (user is not null && !user.TwoFactorEnabled)
            {
                context.Result = new ObjectResult(new ApiResponse<object>
                {
                    Success = false,
                    ErrorCode = MfaSetupRequiredErrorCode,
                    Message = "Contas Admin devem ativar a autenticação em dois fatores (2FA) antes de acessar este recurso."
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
