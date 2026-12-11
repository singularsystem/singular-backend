using SingularSystem.Domain.Access;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Infrastructure.Plans;
using SingularSystem.Services;

namespace SingularSystem.Extensions
{
    public static class PlanExtensions
    {
        public static IServiceCollection AddPlanServices(this IServiceCollection services)
        {
            services.AddScoped<IPlanSubscriptionRepository, PlanSubscriptionRepository>();
            services.AddScoped<ITenantProfessionalConfigRepository, TenantProfessionalConfigRepository>();
            services.AddScoped<ITenantProfessionalConfigService, TenantProfessionalConfigService>();
            services.AddScoped<IPlanService, PlanService>();
            services.AddScoped<ITenantUserService, TenantUserService>();
            services.AddScoped<ITenantContext, TenantContextService>();
            services.AddScoped<IStudentAccessPolicy, StudentAccessPolicy>();
            services.AddSingleton<IRoleProvisioningRule, RoleProvisioningRule>();
            services.AddSingleton<ISubscriptionTransitionCore, SubscriptionTransitionCore>();
            services.AddHostedService<SubscriptionExpirationService>();
            return services;
        }
    }
}
