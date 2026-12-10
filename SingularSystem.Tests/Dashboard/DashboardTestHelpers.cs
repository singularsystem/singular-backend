using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Controllers;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Infrastructure.Plans;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Services;

namespace SingularSystem.Tests.Dashboard
{
    internal sealed class FakeTenantContext : ITenantContext
    {
        public string? TenantId { get; init; }
        public bool IsPrivatePlan { get; init; }
        public PlanSubscription? Subscription { get; init; }
    }

    internal sealed class SpyUserManager : UserManager<ApplicationUser>
    {
        public int GetUsersInRoleCallCount { get; private set; }
        public List<string> RequestedRoles { get; } = new();

        public SpyUserManager(IUserStore<ApplicationUser> store)
            : base(
                store,
                Microsoft.Extensions.Options.Options.Create(new IdentityOptions()),
                new PasswordHasher<ApplicationUser>(),
                Array.Empty<IUserValidator<ApplicationUser>>(),
                Array.Empty<IPasswordValidator<ApplicationUser>>(),
                new UpperInvariantLookupNormalizer(),
                new IdentityErrorDescriber(),
                null!,
                NullLogger<UserManager<ApplicationUser>>.Instance)
        {
        }

        public override Task<IList<ApplicationUser>> GetUsersInRoleAsync(string roleName)
        {
            GetUsersInRoleCallCount++;
            RequestedRoles.Add(roleName);
            return base.GetUsersInRoleAsync(roleName);
        }

        public void ResetSpy()
        {
            GetUsersInRoleCallCount = 0;
            RequestedRoles.Clear();
        }
    }

    internal static class DashboardTestHelpers
    {
        public static async Task<(AppDbContext Db, SpyUserManager UserManager)> CreateInMemoryIdentityAsync(string dbName)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(dbName)
                .Options;
            var db = new AppDbContext(options);

            var roleStore = new RoleStore<IdentityRole>(db);
            var roleManager = new RoleManager<IdentityRole>(
                roleStore,
                Array.Empty<IRoleValidator<IdentityRole>>(),
                new UpperInvariantLookupNormalizer(),
                new IdentityErrorDescriber(),
                NullLogger<RoleManager<IdentityRole>>.Instance);

            foreach (var role in new[]
            {
                "Admin",
                "Secretary",
                "Teacher",
                "SchoolAdmin",
                "AutonomousProfessional",
                "Psychologist",
                "Psychopedagogue",
                "SocialWork"
            })
            {
                await roleManager.CreateAsync(new IdentityRole(role));
            }

            var userStore = new UserStore<ApplicationUser, IdentityRole, AppDbContext>(db);
            var userManager = new SpyUserManager(userStore);
            return (db, userManager);
        }

        public static StatisticsController CreateStatisticsController(
            AppDbContext db,
            UserManager<ApplicationUser> userManager,
            ITenantContext tenantContext,
            string callerUserId)
        {
            var policy = new DashboardStatisticsPolicy();
            var reader = new DashboardTenantReader(
                new TenantProfessionalConfigService(new TenantProfessionalConfigRepository(db)),
                userManager);

            var controller = new StatisticsController(
                db,
                NullLogger<StatisticsController>.Instance,
                userManager,
                tenantContext,
                policy,
                reader);

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, callerUserId)
                    }, "Test"))
                }
            };

            return controller;
        }

        public static ITenantContext MakePrivateTenant(string tenantId, PlanType planType, SubscriptionStatus status = SubscriptionStatus.Active) =>
            new FakeTenantContext
            {
                TenantId = tenantId,
                IsPrivatePlan = true,
                Subscription = new PlanSubscription
                {
                    TenantId = tenantId,
                    PlanType = planType,
                    Status = status,
                    QuotaDocuments = planType == PlanType.Standard ? 20 : 0,
                    StartDate = DateTime.UtcNow.AddDays(-10)
                }
            };

        public static ITenantContext MakePublicTenant() =>
            new FakeTenantContext
            {
                TenantId = null,
                IsPrivatePlan = false,
                Subscription = null
            };
    }
}
