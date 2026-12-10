using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Domain.Statistics;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Dashboard
{
    public sealed class DashboardStatisticsPolicyPropertyTests
    {
        private sealed class FakeTenantContext : ITenantContext
        {
            public string? TenantId { get; init; }
            public bool IsPrivatePlan { get; init; }
            public PlanSubscription? Subscription { get; init; }
        }

        public enum ContextKind
        {
            NullContext,
            PublicoLegacy,
            AdminLegacy,
            PrivateNullSubscription,
            StandardActive,
            GoldenActive,
            EmpresaActive,
            EmpresaPastDue,
            StandardPastDue
        }

        // Feature: modulo-3-3b-dashboard-por-plano, Property 11: A policy decide os campos pelo plano
        // Validates: Requirements 8.1, 8.3, 8.7
        [Property(MaxTest = 100)]
        public Property Policy_Decides_Fields_Strictly_By_Plan(ContextKind kind)
        {
            ITenantContext? ctx = kind switch
            {
                ContextKind.NullContext => null,
                ContextKind.PublicoLegacy => new FakeTenantContext { IsPrivatePlan = false, TenantId = null, Subscription = null },
                ContextKind.AdminLegacy => new FakeTenantContext { IsPrivatePlan = false, TenantId = null, Subscription = new PlanSubscription { PlanType = PlanType.Publico, Status = SubscriptionStatus.Active, TenantId = "" } },
                ContextKind.PrivateNullSubscription => new FakeTenantContext { IsPrivatePlan = true, TenantId = "t-1", Subscription = null },
                ContextKind.StandardActive => new FakeTenantContext { IsPrivatePlan = true, TenantId = "t-1", Subscription = new PlanSubscription { PlanType = PlanType.Standard, Status = SubscriptionStatus.Active, TenantId = "t-1" } },
                ContextKind.GoldenActive => new FakeTenantContext { IsPrivatePlan = true, TenantId = "t-2", Subscription = new PlanSubscription { PlanType = PlanType.Golden, Status = SubscriptionStatus.Active, TenantId = "t-2" } },
                ContextKind.EmpresaActive => new FakeTenantContext { IsPrivatePlan = true, TenantId = "t-3", Subscription = new PlanSubscription { PlanType = PlanType.Empresa, Status = SubscriptionStatus.Active, TenantId = "t-3" } },
                ContextKind.EmpresaPastDue => new FakeTenantContext { IsPrivatePlan = true, TenantId = "t-3", Subscription = new PlanSubscription { PlanType = PlanType.Empresa, Status = SubscriptionStatus.PastDue, TenantId = "t-3" } },
                ContextKind.StandardPastDue => new FakeTenantContext { IsPrivatePlan = true, TenantId = "t-1", Subscription = new PlanSubscription { PlanType = PlanType.Standard, Status = SubscriptionStatus.PastDue, TenantId = "t-1" } },
                _ => null
            };

            var policy = new DashboardStatisticsPolicy();
            var access = policy.Resolve(ctx);

            bool ok = kind switch
            {
                ContextKind.NullContext or ContextKind.PublicoLegacy or ContextKind.AdminLegacy =>
                    access == DashboardFieldAccess.Full &&
                    access.IncludeReportFields &&
                    access.IncludeGeographicFields &&
                    !access.RestrictToTenantAreas &&
                    !access.IgnoreGeographicFilters,

                ContextKind.EmpresaActive or ContextKind.EmpresaPastDue =>
                    access.IncludeReportFields &&
                    !access.IncludeGeographicFields &&
                    access.RestrictToTenantAreas &&
                    access.IgnoreGeographicFilters,

                ContextKind.PrivateNullSubscription or ContextKind.StandardActive or ContextKind.GoldenActive or ContextKind.StandardPastDue =>
                    !access.IncludeReportFields &&
                    !access.IncludeGeographicFields &&
                    !access.RestrictToTenantAreas &&
                    access.IgnoreGeographicFilters,

                _ => false
            };

            return ok.ToProperty();
        }
    }
}
