using SingularSystem.Domain.Statistics;
using SingularSystem.DTOs.Statistics;

namespace SingularSystem.Services
{
    public static class DashboardFilterScope
    {
        public static DashboardFilter Apply(DashboardFilter filter, DashboardFieldAccess access)
        {
            if (!access.IgnoreGeographicFilters)
            {
                return filter;
            }

            return filter.CloneWith(state: null, city: null, schoolId: null);
        }

        public static StatisticFilter Apply(StatisticFilter filter, DashboardFieldAccess access)
        {
            if (!access.IgnoreGeographicFilters)
            {
                return filter;
            }

            return filter.CloneWith(state: null, city: null, schoolId: null);
        }
    }
}
