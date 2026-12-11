using System;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Services;

namespace SingularSystem.Tests.Admin
{
    public sealed class RoleProvisioningRulePropertyTests
    {
        // Feature: modulo-5-painel-admin-plataforma, Property 8: Atribuição de roles do titular depende só do Plano
        // Validates: Requirements 5.2, 6.2
        [Property(MaxTest = 100)]
        public Property Titular_roles_depend_solely_on_PlanType(PositiveInt seed)
        {
            var rule = new RoleProvisioningRule();
            var plans = new[] { PlanType.Standard, PlanType.Golden, PlanType.Empresa, PlanType.Publico };
            var plan = plans[seed.Get % plans.Length];

            if (plan == PlanType.Publico)
            {
                try
                {
                    rule.RolesFor(plan);
                    return false.ToProperty().Label("Publico deveria lançar ArgumentException");
                }
                catch (ArgumentException)
                {
                    return true.ToProperty();
                }
            }

            var roles = rule.RolesFor(plan);
            var neverAdmin = !roles.Contains("Admin", StringComparer.OrdinalIgnoreCase);

            var expectedMatch = plan switch
            {
                PlanType.Standard or PlanType.Golden =>
                    roles.Count == 2 &&
                    roles.Contains("AutonomousProfessional", StringComparer.Ordinal) &&
                    roles.Contains("Teacher", StringComparer.Ordinal),
                PlanType.Empresa =>
                    roles.Count == 1 &&
                    roles.Contains("SchoolAdmin", StringComparer.Ordinal),
                _ => false
            };

            return (neverAdmin && expectedMatch).ToProperty()
                .Label($"plan={plan}, roles={string.Join(",", roles)}");
        }
    }
}
