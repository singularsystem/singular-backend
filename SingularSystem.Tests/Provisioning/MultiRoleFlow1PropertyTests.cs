using System;
using System.Collections.Generic;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.Provisioning
{
    public sealed class MultiRoleFlow1PropertyTests
    {
        public sealed record MultiRoleCase(int Seed, string RoleList, PlanType PlanType);

        public static class MultiRoleCaseArb
        {
            public static Arbitrary<MultiRoleCase> Arbitrary()
            {
                var roleCombos = new[]
                {
                    ("SchoolAdmin", PlanType.Empresa),
                    ("AutonomousProfessional,Teacher", PlanType.Standard),
                    ("AutonomousProfessional, Teacher", PlanType.Golden),
                    ("Teacher,AutonomousProfessional", PlanType.Standard),
                    ("SchoolAdmin, Teacher", PlanType.Empresa),
                    ("AutonomousProfessional,Teacher,Psychologist", PlanType.Golden)
                };

                return (from seed in Gen.Choose(1, 100000)
                        from combo in Gen.Elements(roleCombos)
                        select new MultiRoleCase(seed, combo.Item1, combo.Item2)).ToArbitrary();
            }
        }

        // Feature: modulo-4-frontend-checkout-primeiro-acesso, Property 19: Fluxo 1 cria a conta com todas as roles do mapeamento, sem role com vírgula no nome em AspNetRoles
        // Validates: Requirements 12.1, 13.1
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(MultiRoleCaseArb) })]
        public Property Flow1_creates_account_with_all_mapping_roles_and_no_comma_role_in_roles_table(MultiRoleCase c)
        {
            using var harness = new CheckoutTestHarness();

            var productId = $"custom-prod-{c.Seed}";
            var map = new CheckoutProductPlanMap
            {
                Id = Guid.NewGuid(),
                Gateway = "Kiwify",
                ProductId = productId,
                PlanType = c.PlanType,
                QuotaDocuments = c.PlanType == PlanType.Standard ? 5 : 0,
                DefaultMaxUsers = c.PlanType == PlanType.Empresa ? 5 : 0,
                Role = c.RoleList,
                PeriodMonths = 1
            };
            harness.Db.CheckoutProductPlanMaps.Add(map);
            harness.Db.SaveChanges();

            var ev = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = $"ord-mr-{c.Seed}",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = $"multirole{c.Seed}@exemplo.com",
                BuyerName = "Profissional MultiRole",
                ProductId = productId
            };

            var result = harness.ProvisioningService
                .ProvisionApprovedOrderInTransactionAsync(ev)
                .GetAwaiter()
                .GetResult();
            harness.Db.SaveChanges();

            var user = harness.UserManager.FindByIdAsync(result.UserId).GetAwaiter().GetResult()!;
            var actualRoles = harness.UserManager.GetRolesAsync(user).GetAwaiter().GetResult()
                .OrderBy(r => r, StringComparer.Ordinal)
                .ToArray();
            var expectedRoles = map.GetRoles()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(r => r, StringComparer.Ordinal)
                .ToArray();

            var allDbRoleNames = harness.Db.Roles.AsNoTracking().Select(r => r.Name ?? string.Empty).ToList();
            var noCommaInRolesTable = allDbRoleNames.All(n => !n.Contains(','));
            var exactSetMatch = actualRoles.SequenceEqual(expectedRoles, StringComparer.OrdinalIgnoreCase);

            return (exactSetMatch && noCommaInRolesTable)
                .ToProperty()
                .Label($"actual=[{string.Join(",", actualRoles)}], expected=[{string.Join(",", expectedRoles)}], dbRoles=[{string.Join("|", allDbRoleNames)}]");
        }
    }
}
