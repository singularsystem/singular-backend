using System;
using System.Collections.Generic;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Identity;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.Provisioning
{
    public sealed class EmpresaRolesPropertyTests
    {
        public sealed record EmpresaRoleCase(int Seed, string[] InitialManagedRoles, bool HasExtraNonManagedRole);

        public static class EmpresaRoleCaseArb
        {
            public static Arbitrary<EmpresaRoleCase> Arbitrary()
            {
                var managedSets = new[]
                {
                    Array.Empty<string>(),
                    new[] { "ClinicAdmin" },
                    new[] { "SchoolAdmin" },
                    new[] { "AutonomousProfessional" },
                    new[] { "AutonomousProfessional", "Teacher" },
                    new[] { "ClinicAdmin", "SchoolAdmin" },
                    new[] { "AutonomousProfessional", "Teacher", "ClinicAdmin" }
                };

                return (from seed in Gen.Choose(1, 100000)
                        from set in Gen.Elements(managedSets)
                        from extra in Arb.Generate<bool>()
                        select new EmpresaRoleCase(seed, set, extra)).ToArbitrary();
            }
        }

        // Feature: modulo-4-frontend-checkout-primeiro-acesso, Property 20: Provisionamento do plano Empresa converge para SchoolAdmin de forma idempotente
        // Validates: Requirements 12.1, 12.3, 12.4, 12.5
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(EmpresaRoleCaseArb) })]
        public Property Empresa_provisioning_converges_managed_roles_to_SchoolAdmin_idempotently(EmpresaRoleCase c)
        {
            using var harness = new CheckoutTestHarness();
            var managedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "AutonomousProfessional", "Teacher", "ClinicAdmin", "SchoolAdmin"
            };

            var userId = Guid.NewGuid().ToString();
            var email = $"emp-conv-{c.Seed}@exemplo.com";
            var user = new ApplicationUser
            {
                Id = userId,
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                FullName = "Gestor Teste",
                TenantId = userId,
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                DateOfBirth = new DateTime(1985, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Sex = Sex.None,
                Address = string.Empty,
                City = string.Empty,
                State = string.Empty
            };
            harness.UserManager.CreateAsync(user).GetAwaiter().GetResult();

            var toAssign = new List<string>(c.InitialManagedRoles);
            if (c.HasExtraNonManagedRole)
            {
                toAssign.Add("Psychologist");
            }

            foreach (var roleName in toAssign)
            {
                if (!harness.RoleManager.RoleExistsAsync(roleName).GetAwaiter().GetResult())
                {
                    harness.RoleManager.CreateAsync(new IdentityRole(roleName)).GetAwaiter().GetResult();
                }
                harness.UserManager.AddToRoleAsync(user, roleName).GetAwaiter().GetResult();
            }

            var ev1 = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = $"ord-emp1-{c.Seed}",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = email,
                BuyerName = user.FullName,
                ProductId = "kiwify-plan-empresa",
                MaxUsers = 5
            };

            harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(ev1).GetAwaiter().GetResult();
            harness.Db.SaveChanges();

            var rolesAfterFirst = harness.UserManager.GetRolesAsync(user).GetAwaiter().GetResult();

            // Segunda aplicação (idempotência)
            var ev2 = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = $"ord-emp2-{c.Seed}",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = email,
                BuyerName = user.FullName,
                ProductId = "kiwify-plan-empresa",
                MaxUsers = 5
            };
            harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(ev2).GetAwaiter().GetResult();
            harness.Db.SaveChanges();

            var rolesAfterSecond = harness.UserManager.GetRolesAsync(user).GetAwaiter().GetResult();

            var managedFirst = rolesAfterFirst.Where(r => managedSet.Contains(r)).ToArray();
            var managedSecond = rolesAfterSecond.Where(r => managedSet.Contains(r)).ToArray();

            var ok = managedFirst.SequenceEqual(new[] { "SchoolAdmin" })
                && managedSecond.SequenceEqual(new[] { "SchoolAdmin" })
                && rolesAfterFirst.OrderBy(r => r).SequenceEqual(rolesAfterSecond.OrderBy(r => r))
                && (!c.HasExtraNonManagedRole || rolesAfterSecond.Contains("Psychologist"));

            return ok.ToProperty()
                .Label($"first=[{string.Join(",", rolesAfterFirst)}], second=[{string.Join(",", rolesAfterSecond)}]");
        }
    }
}
