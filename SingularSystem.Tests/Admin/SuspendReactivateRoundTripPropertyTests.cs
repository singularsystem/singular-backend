using System;
using System.Collections.Generic;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;

namespace SingularSystem.Tests.Admin
{
    public sealed class SuspendReactivateRoundTripPropertyTests
    {
        private static readonly PlanType[] PaidPlans = { PlanType.Standard, PlanType.Golden, PlanType.Empresa };

        // Feature: modulo-5-painel-admin-plataforma, Property 4: Suspender e reativar formam ida e volta
        // Validates: Requirements 8.6, 8.12
        [Property(MaxTest = 100)]
        public Property Suspend_then_reactivate_preserves_Active_status_and_all_tenant_data(
            PositiveInt planSeed,
            PositiveInt quotaSeed,
            PositiveInt maxUsersSeed,
            PositiveInt subCountSeed,
            bool hasFutureEndDate)
        {
            using var fx = new AdminServiceTestFixture();

            var plan = PaidPlans[planSeed.Get % PaidPlans.Length];
            var quota = quotaSeed.Get % 50;
            var maxUsers = plan == PlanType.Empresa ? (maxUsersSeed.Get % 10) + 1 : 0;
            var subCount = plan == PlanType.Empresa ? subCountSeed.Get % 5 : 0;

            var admin = fx.CreateUser("admin-actor", "admin@singularsystem.com.br", "Admin", null);
            var tenantId = "tenant-rt-1";
            var owner = fx.CreateUser(tenantId, "owner@tenant.com", "Titular", plan == PlanType.Empresa ? tenantId : null);
            fx.EnsureRoleAndAssign(owner, plan == PlanType.Empresa ? "SchoolAdmin" : "Teacher");

            var expectedSubRoles = new Dictionary<string, string[]>();
            for (var i = 0; i < subCount; i++)
            {
                var subId = $"sub-{i}";
                var subUser = fx.CreateUser(subId, $"sub{i}@tenant.com", $"Sub {i}", tenantId);
                var role = i % 2 == 0 ? "Teacher" : "Psychologist";
                fx.EnsureRoleAndAssign(subUser, role);
                expectedSubRoles[subId] = new[] { role };
            }

            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = tenantId,
                PlanType = plan,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = quota,
                MaxUsers = maxUsers,
                StartDate = DateTime.UtcNow.AddDays(-5),
                EndDate = hasFutureEndDate ? DateTime.UtcNow.AddDays(30) : null,
                CreatedAt = DateTime.UtcNow.AddDays(-5)
            };
            fx.Db.PlanSubscriptions.Add(sub);
            fx.Db.SaveChanges();

            var initialDetail = fx.Reader.GetDetailAsync(tenantId).GetAwaiter().GetResult()!;

            // 1. Suspend
            var suspendRes = fx.Service.SuspendAsync(
                tenantId,
                new StatusActionRequest("Suspensão temporária para teste de ida e volta.", initialDetail.Current.ConcurrencyStamp),
                admin.Id,
                "corr-1").GetAwaiter().GetResult();

            // 2. Reactivate using updated ConcurrencyStamp
            var reactivateRes = fx.Service.ReactivateAsync(
                tenantId,
                new StatusActionRequest("Reativação imediata após regularização do cliente.", suspendRes.Tenant.ConcurrencyStamp),
                admin.Id,
                "corr-2").GetAwaiter().GetResult();

            var finalDetail = fx.Reader.GetDetailAsync(tenantId).GetAwaiter().GetResult()!;

            var statusIsActive = reactivateRes.Tenant.Status == SubscriptionStatus.Active;
            var planPreserved = finalDetail.Current.PlanType == plan &&
                                finalDetail.Current.QuotaDocuments == quota &&
                                finalDetail.Current.MaxUsers == maxUsers;

            var subordinatesPreserved = expectedSubRoles.All(kvp =>
            {
                var u = finalDetail.Users.FirstOrDefault(x => x.UserId == kvp.Key);
                return u is not null && u.IsActive && u.Roles.SequenceEqual(kvp.Value);
            });

            return (statusIsActive && planPreserved && subordinatesPreserved).ToProperty()
                .Label($"plan={plan}, status={reactivateRes.Tenant.Status}, planPreserved={planPreserved}, subs={subordinatesPreserved}");
        }
    }
}
