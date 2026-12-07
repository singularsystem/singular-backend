using System;
using System.Collections.Generic;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Migrations;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.Provisioning
{
    public sealed class AutonomoRolesPropertyTests
    {
        public sealed record AutonomoRoleCase(
            int Seed,
            string[] InitialManagedRoles,
            PlanType? SubscriptionPlan,
            bool ViaMigration);

        public static class AutonomoRoleCaseArb
        {
            public static Arbitrary<AutonomoRoleCase> Arbitrary()
            {
                var managedSets = new[]
                {
                    new[] { "AutonomousProfessional" },
                    new[] { "AutonomousProfessional", "Teacher" },
                    new[] { "ClinicAdmin" },
                    new[] { "SchoolAdmin" },
                    Array.Empty<string>()
                };

                var plans = new PlanType?[] { PlanType.Standard, PlanType.Golden, null };

                return (from seed in Gen.Choose(1, 100000)
                        from set in Gen.Elements(managedSets)
                        from plan in Gen.Elements(plans)
                        from viaMig in Arb.Generate<bool>()
                        select new AutonomoRoleCase(seed, set, plan, viaMig)).ToArbitrary();
            }
        }

        // Feature: modulo-4-frontend-checkout-primeiro-acesso, Property 21: Provisionamento de Standard/Golden converge para Teacher + AutonomousProfessional, preservando usuários sem assinatura localizável
        // Validates: Requirements 13.1, 13.2, 13.3, 13.4, 13.5, 13.8
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(AutonomoRoleCaseArb) })]
        public Property Standard_and_Golden_converge_to_Teacher_and_AutonomousProfessional_and_preserve_unsubscribed_users(AutonomoRoleCase c)
        {
            using var harness = new CheckoutTestHarness();
            var managedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "AutonomousProfessional", "Teacher", "ClinicAdmin", "SchoolAdmin"
            };

            var userId = Guid.NewGuid().ToString();
            var email = $"auto-conv-{c.Seed}@exemplo.com";
            var user = new ApplicationUser
            {
                Id = userId,
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                FullName = "Profissional Autônomo",
                TenantId = userId,
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                DateOfBirth = new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Sex = Sex.None,
                Address = string.Empty,
                City = string.Empty,
                State = string.Empty
            };
            harness.UserManager.CreateAsync(user).GetAwaiter().GetResult();

            foreach (var roleName in c.InitialManagedRoles)
            {
                if (!harness.RoleManager.RoleExistsAsync(roleName).GetAwaiter().GetResult())
                {
                    harness.RoleManager.CreateAsync(new IdentityRole(roleName)).GetAwaiter().GetResult();
                }
                harness.UserManager.AddToRoleAsync(user, roleName).GetAwaiter().GetResult();
            }

            if (c.SubscriptionPlan.HasValue)
            {
                harness.Db.PlanSubscriptions.Add(new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = userId,
                    PlanType = c.SubscriptionPlan.Value,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = c.SubscriptionPlan.Value == PlanType.Standard ? 5 : 0,
                    MaxUsers = 0,
                    StartDate = DateTime.UtcNow,
                    CreatedAt = DateTime.UtcNow
                });
                harness.Db.SaveChanges();
            }

            var expectedPair = new[] { "AutonomousProfessional", "Teacher" };

            if (c.ViaMigration)
            {
                // Executa SQL da migration duas vezes (idempotência)
                harness.Db.Database.ExecuteSqlRaw(Migration_Roles_Checkout.SqliteUserRolesFixSql);
                var afterFirst = harness.UserManager.GetRolesAsync(user).GetAwaiter().GetResult().OrderBy(r => r).ToArray();

                harness.Db.Database.ExecuteSqlRaw(Migration_Roles_Checkout.SqliteUserRolesFixSql);
                var afterSecond = harness.UserManager.GetRolesAsync(user).GetAwaiter().GetResult().OrderBy(r => r).ToArray();

                var idempotent = afterFirst.SequenceEqual(afterSecond);
                var hasAuto = c.InitialManagedRoles.Contains("AutonomousProfessional");
                var hasClinic = c.InitialManagedRoles.Contains("ClinicAdmin");

                if (hasAuto && c.SubscriptionPlan.HasValue)
                {
                    var ok = idempotent && expectedPair.All(r => afterSecond.Contains(r));
                    return ok.ToProperty().Label($"mig-sub roles=[{string.Join(",", afterSecond)}]");
                }

                if (hasAuto && !c.SubscriptionPlan.HasValue)
                {
                    // Sem assinatura localizável: roles mantidas inalteradas (exceto ClinicAdmin se houvesse)
                    var expectedPreserved = c.InitialManagedRoles.OrderBy(r => r).ToArray();
                    var ok = idempotent && afterSecond.SequenceEqual(expectedPreserved);
                    return ok.ToProperty().Label($"mig-nosub actual=[{string.Join(",", afterSecond)}], expected=[{string.Join(",", expectedPreserved)}]");
                }

                if (hasClinic)
                {
                    var ok = idempotent && afterSecond.Contains("SchoolAdmin") && !afterSecond.Contains("ClinicAdmin");
                    return ok.ToProperty().Label($"mig-clinic actual=[{string.Join(",", afterSecond)}]");
                }

                return idempotent.ToProperty().Label($"mig-other idempotent={idempotent}");
            }
            else
            {
                var productId = (c.SubscriptionPlan ?? PlanType.Standard) == PlanType.Golden
                    ? "kiwify-plan-golden"
                    : "kiwify-plan-standard";

                harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(new CheckoutEvent
                {
                    Gateway = "Kiwify",
                    ExternalOrderId = $"ord-auto1-{c.Seed}",
                    EventType = CheckoutEventType.OrderApproved,
                    BuyerEmail = email,
                    BuyerName = user.FullName,
                    ProductId = productId
                }).GetAwaiter().GetResult();
                harness.Db.SaveChanges();

                var firstManaged = harness.UserManager.GetRolesAsync(user).GetAwaiter().GetResult()
                    .Where(r => managedSet.Contains(r)).OrderBy(r => r).ToArray();

                harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(new CheckoutEvent
                {
                    Gateway = "Kiwify",
                    ExternalOrderId = $"ord-auto2-{c.Seed}",
                    EventType = CheckoutEventType.OrderApproved,
                    BuyerEmail = email,
                    BuyerName = user.FullName,
                    ProductId = productId
                }).GetAwaiter().GetResult();
                harness.Db.SaveChanges();

                var secondManaged = harness.UserManager.GetRolesAsync(user).GetAwaiter().GetResult()
                    .Where(r => managedSet.Contains(r)).OrderBy(r => r).ToArray();

                var ok = firstManaged.SequenceEqual(expectedPair) && secondManaged.SequenceEqual(expectedPair);
                return ok.ToProperty().Label($"prov first=[{string.Join(",", firstManaged)}], second=[{string.Join(",", secondManaged)}]");
            }
        }
    }
}
