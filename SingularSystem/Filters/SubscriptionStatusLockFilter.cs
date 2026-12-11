using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SingularSystem.Authorization;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Models;

namespace SingularSystem.Filters
{
    public class SubscriptionStatusLockFilter : IAsyncActionFilter
    {
        private readonly ITenantContext _tenantContext;

        public SubscriptionStatusLockFilter(ITenantContext tenantContext)
        {
            _tenantContext = tenantContext;
        }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            // Req 20.1–20.3: isenção restrita às rotas do Painel_Admin quando o chamador possui a Politica_Plataforma (role Admin),
            // avaliada antes de consultar ITenantContext.Subscription e sem alterar SubscriptionLockOptions.ExemptRouteTemplates.
            var template = context.ActionDescriptor.AttributeRouteInfo?.Template?.Trim('/');
            if (template is not null &&
                IsAdminPanelRouteTemplate(template) &&
                (context.HttpContext.User?.IsInRole("Admin") ?? false))
            {
                await next();
                return;
            }

            // Sem assinatura (Público legado ou anônimo): trava não se aplica (Req 10.3).
            // O critério é a existência de assinatura, e não IsPrivatePlan: assinaturas do tipo Publico
            // provisionadas via webhook também são travadas quando PastDue/Suspended/Cancelled.
            if (_tenantContext.Subscription is null)
            {
                await next();
                return;
            }

            if (template is not null && SubscriptionLockOptions.ExemptRouteTemplates.Contains(template))
            {
                await next();
                return;
            }

            var denial = SubscriptionStatusRules.EvaluateDetailed(
                _tenantContext.Subscription.Status, context.HttpContext.Request.Method);

            if (denial is not null)
            {
                context.Result = new ObjectResult(new ApiResponse<object>
                {
                    Success = false,
                    Message = denial.Message,
                    ErrorCode = denial.ErrorCode
                })
                {
                    StatusCode = StatusCodes.Status403Forbidden
                };
                return;
            }

            await next();
        }

        private static bool IsAdminPanelRouteTemplate(string template)
        {
            return template.Equals("api/v1/admin/tenants", StringComparison.OrdinalIgnoreCase)
                || template.StartsWith("api/v1/admin/tenants/", StringComparison.OrdinalIgnoreCase)
                || template.Equals("api/v1/admin/audit", StringComparison.OrdinalIgnoreCase)
                || template.StartsWith("api/v1/admin/audit/", StringComparison.OrdinalIgnoreCase);
        }
    }
}
