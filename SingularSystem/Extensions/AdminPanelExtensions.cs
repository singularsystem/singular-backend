using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Authorization;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Idempotency;
using SingularSystem.Domain.Plans;
using SingularSystem.Filters;
using SingularSystem.Services;

namespace SingularSystem.Extensions
{
    public static class AdminPanelExtensions
    {
        public static IServiceCollection AddAdminPanelServices(this IServiceCollection services)
        {
            services.AddScoped<IAdminAuditService, AdminAuditService>();
            services.AddScoped<IPlatformTenantReader, PlatformTenantReader>();
            services.AddScoped<IAdminSubscriptionService, AdminSubscriptionService>();
            services.AddScoped<IIdempotencyService, IdempotencyService>();
            services.AddScoped<IdempotencyActionFilter>();
            services.AddSingleton<IAuthorizationMiddlewareResultHandler, AdminSecurityAuthorizationResultHandler>();
            return services;
        }
    }
}
