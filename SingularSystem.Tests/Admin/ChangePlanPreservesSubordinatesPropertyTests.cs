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
    public sealed class ChangePlanPreservesSubordinatesPropertyTests
    {
        // Feature: modulo-5-painel-admin-plataforma, Property 7: Troca de plano preserva os usuários subordinados
        // Validates: Requirements 6.9, 6.11
        [Property(MaxTest = 100)]
        public Property ChangePlan_from_Empresa_to_Standard_or_Golden_preserves_subordinates_and_updates_only_owner(
            PositiveInt subCountSeed,
            bool toGolden)
        {
            using var fx = new AdminServiceTestFixture();

            var subCount = subCountSeed.Get % 11; // 0..10 subordinados
            var targetPlan = toGolden ? PlanType.Golden : PlanType.Standard;

            var admin = fx.CreateUser("admin-cp", "admin@singularsystem.com.br", "Admin", null);
            var tenantId = "tenant-cp-1";
            var owner = fx.CreateUser(tenantId, "owner@empresa.com", "Diretor", tenantId);
            fx.EnsureRoleAndAssign(owner, "SchoolAdmin");

            var subExpectedRoles = new Dictionary<string, string>();
            for (var i = 0; i < subCount; i++)
            {
                var role = (i % 3) switch
                {
                    0 => "Teacher",
                    1 => "Psychologist",
                    _ => "Secretary"
                };
                var subUser = fx.CreateUser($"sub-cp-{i}", $"subcp{i}@empresa.com", $"Sub {i}", tenantId);
                fx.EnsureRoleAndAssign(subUser, role);
                subExpectedRoles[subUser.Id] = role;
            }

            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = tenantId,
                PlanType = PlanType.Empresa,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 0,
                MaxUsers = 5,
                StartDate = DateTime.UtcNow.AddDays(-10),
                CreatedAt = DateTime.UtcNow.AddDays(-10)
            };
            fx.Db.PlanSubscriptions.Add(sub);
            fx.Db.SaveChanges();

            var res = fx.Service.ChangePlanAsync(
                tenantId,
                new ChangePlanRequest(targetPlan, null, null, "Downgrade comercial acordado com o cliente.", sub.ConcurrencyStamp),
                admin.Id,
                "corr-cp").GetAwaiter().GetResult();

            var detail = fx.Reader.GetDetailAsync(tenantId).GetAwaiter().GetResult()!;

            // 1. Only one current subscription and updated plan
            var singleCurrentPlan = fx.Db.PlanSubscriptions.AsNoTracking().Count(s => s.TenantId == tenantId) == 1 &&
                                    detail.Current.PlanType == targetPlan;

            // 2. Owner roles updated to target plan & TenantId nulled
            var reloadedOwner = fx.UserManager.FindByIdAsync(tenantId).GetAwaiter().GetResult()!;
            var ownerRoles = fx.UserManager.GetRolesAsync(reloadedOwner).GetAwaiter().GetResult().OrderBy(r => r).ToArray();
            var ownerUpdated = reloadedOwner.TenantId is null &&
                               ownerRoles.SequenceEqual(new[] { "AutonomousProfessional", "Teacher" });

            // 3. Subordinates retained active with identical roles
            var subordinatesIntact = subExpectedRoles.All(kvp =>
            {
                var u = detail.Users.FirstOrDefault(x => x.UserId == kvp.Key);
                return u is not null && u.IsActive && u.Roles.SequenceEqual(new[] { kvp.Value });
            });

            var retainedFlagMatches = res.SubordinatesRetained == (subCount > 0) &&
                                      (!res.SubordinatesRetained || res.SubordinateCount == subCount);

            return (singleCurrentPlan && ownerUpdated && subordinatesIntact && retainedFlagMatches).ToProperty()
                .Label($"subCount={subCount}, target={targetPlan}, ownerOk={ownerUpdated}, subsOk={subordinatesIntact}, retained={res.SubordinatesRetained}");
        }
    }
}
