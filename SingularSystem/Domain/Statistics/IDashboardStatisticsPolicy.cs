using SingularSystem.Domain.Tenancy;

namespace SingularSystem.Domain.Statistics
{
    public sealed record DashboardFieldAccess(
        bool IncludeReportFields,
        bool IncludeGeographicFields,
        bool RestrictToTenantAreas)
    {
        public static readonly DashboardFieldAccess Full = new(true, true, false);
        public bool IgnoreGeographicFilters => !IncludeGeographicFields;
    }

    public interface IDashboardStatisticsPolicy
    {
        DashboardFieldAccess Resolve(ITenantContext? tenant);
    }
}
