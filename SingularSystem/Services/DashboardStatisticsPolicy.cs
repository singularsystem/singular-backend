using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Domain.Statistics;
using SingularSystem.Domain.Tenancy;

namespace SingularSystem.Services
{
    public sealed class DashboardStatisticsPolicy : IDashboardStatisticsPolicy
    {
        public DashboardFieldAccess Resolve(ITenantContext? tenant)
        {
            if (tenant == null || !tenant.IsPrivatePlan)
            {
                return DashboardFieldAccess.Full;
            }

            if (tenant.Subscription == null)
            {
                // Fail closed when IsPrivatePlan is true without a subscription
                return new DashboardFieldAccess(false, false, false);
            }

            return tenant.Subscription.PlanType switch
            {
                PlanType.Publico => DashboardFieldAccess.Full,
                PlanType.Empresa => new DashboardFieldAccess(
                    IncludeReportFields: true,
                    IncludeGeographicFields: false,
                    RestrictToTenantAreas: true),
                PlanType.Standard or PlanType.Golden => new DashboardFieldAccess(
                    IncludeReportFields: false,
                    IncludeGeographicFields: false,
                    RestrictToTenantAreas: false),
                _ => new DashboardFieldAccess(false, false, false)
            };
        }
    }
}
