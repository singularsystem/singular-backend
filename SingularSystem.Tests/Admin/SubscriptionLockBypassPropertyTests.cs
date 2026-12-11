using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Authorization;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Filters;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Admin
{
    public sealed class SubscriptionLockBypassPropertyTests
    {
        private static readonly SubscriptionStatus[] AllStatuses =
        {
            SubscriptionStatus.Active,
            SubscriptionStatus.PastDue,
            SubscriptionStatus.Suspended,
            SubscriptionStatus.Cancelled
        };

        private static readonly string[] PanelRoutes =
        {
            "api/v1/admin/tenants",
            "api/v1/admin/tenants/{tenantId}",
            "api/v1/admin/tenants/{tenantId}/subscription/suspend",
            "api/v1/admin/audit"
        };

        private static readonly string[] NonPanelRoutes =
        {
            "api/v1/students",
            "api/v1/peis",
            "api/v1/reports"
        };

        private static readonly string[] AllMethods = { "GET", "POST", "PUT", "DELETE" };

        private static (ActionExecutingContext Context, bool[] NextCalled) CreateContext(
            string method,
            string routeTemplate,
            ITenantContext tenantContext,
            string? role)
        {
            var services = new ServiceCollection();
            services.AddSingleton(tenantContext);

            var httpContext = new DefaultHttpContext
            {
                RequestServices = services.BuildServiceProvider()
            };
            httpContext.Request.Method = method;

            if (role is not null)
            {
                var identity = new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.NameIdentifier, "u-1"), new Claim(ClaimTypes.Role, role) },
                    "TestAuth");
                httpContext.User = new ClaimsPrincipal(identity);
            }

            var descriptor = new ActionDescriptor
            {
                AttributeRouteInfo = new AttributeRouteInfo { Template = routeTemplate }
            };

            var actionContext = new ActionContext(httpContext, new RouteData(), descriptor);
            var ctx = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());
            var nextCalled = new[] { false };
            return (ctx, nextCalled);
        }

        private static ActionExecutionDelegate MakeNext(bool[] flag, ActionExecutingContext ctx) => () =>
        {
            flag[0] = true;
            return Task.FromResult(new ActionExecutedContext(ctx, new List<IFilterMetadata>(), ctx.Controller));
        };

        // Feature: modulo-5-painel-admin-plataforma, Property 14: Rotas do painel nunca são bloqueadas pela trava de assinatura do próprio Admin
        // Validates: Requirements 20.1, 20.2
        [Property(MaxTest = 100)]
        public Property Admin_panel_routes_never_blocked_by_admin_tenant_lock_while_other_routes_and_roles_unchanged(
            PositiveInt statusIdx,
            PositiveInt panelIdx,
            PositiveInt nonPanelIdx,
            PositiveInt methodIdx)
        {
            var status = AllStatuses[statusIdx.Get % AllStatuses.Length];
            var panelRoute = PanelRoutes[panelIdx.Get % PanelRoutes.Length];
            var nonPanelRoute = NonPanelRoutes[nonPanelIdx.Get % NonPanelRoutes.Length];
            var method = AllMethods[methodIdx.Get % AllMethods.Length];

            var tenantContext = new TenantContextService
            {
                TenantId = "admin-self-tenant",
                IsPrivatePlan = true,
                Subscription = new PlanSubscription { Status = status, PlanType = PlanType.Standard }
            };
            var filter = new SubscriptionStatusLockFilter(tenantContext);

            // 1. Admin on panel route -> ALWAYS allowed regardless of Admin's own subscription status
            var (ctxAdminPanel, nextAdminPanel) = CreateContext(method, panelRoute, tenantContext, "Admin");
            filter.OnActionExecutionAsync(ctxAdminPanel, MakeNext(nextAdminPanel, ctxAdminPanel)).GetAwaiter().GetResult();
            var adminPanelAllowed = nextAdminPanel[0] && ctxAdminPanel.Result is null;

            // 2. Admin on non-panel route -> follows SubscriptionStatusRules identically to any other user
            var (ctxAdminOther, nextAdminOther) = CreateContext(method, nonPanelRoute, tenantContext, "Admin");
            filter.OnActionExecutionAsync(ctxAdminOther, MakeNext(nextAdminOther, ctxAdminOther)).GetAwaiter().GetResult();
            var expectedOtherBlocked = SubscriptionStatusRules.EvaluateDetailed(status, method) is not null;
            var adminOtherMatches = expectedOtherBlocked
                ? !nextAdminOther[0] && ctxAdminOther.Result is ObjectResult { StatusCode: StatusCodes.Status403Forbidden }
                : nextAdminOther[0] && ctxAdminOther.Result is null;

            // 3. Non-Admin on panel route -> still evaluated by SubscriptionStatusLockFilter (not exempted)
            var (ctxNonAdminPanel, nextNonAdminPanel) = CreateContext(method, panelRoute, tenantContext, "SchoolAdmin");
            filter.OnActionExecutionAsync(ctxNonAdminPanel, MakeNext(nextNonAdminPanel, ctxNonAdminPanel)).GetAwaiter().GetResult();
            var nonAdminPanelMatches = expectedOtherBlocked
                ? !nextNonAdminPanel[0] && ctxNonAdminPanel.Result is ObjectResult { StatusCode: StatusCodes.Status403Forbidden }
                : nextNonAdminPanel[0] && ctxNonAdminPanel.Result is null;

            return (adminPanelAllowed && adminOtherMatches && nonAdminPanelMatches).ToProperty()
                .Label($"status={status}, method={method}, panel={panelRoute}, adminPanel={adminPanelAllowed}, adminOther={adminOtherMatches}, nonAdminPanel={nonAdminPanelMatches}");
        }

        [Fact]
        public void SubscriptionLockOptions_ExemptRouteTemplates_contains_no_admin_routes()
        {
            Assert.DoesNotContain(
                SubscriptionLockOptions.ExemptRouteTemplates,
                t => t.Contains("admin", StringComparison.OrdinalIgnoreCase));
        }
    }
}
