using System;
using System.Collections.Generic;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;

namespace SingularSystem.Services
{
    public sealed class RoleProvisioningRule : IRoleProvisioningRule
    {
        private static readonly IReadOnlyList<string> ManagedRolesList = new[]
        {
            "AutonomousProfessional",
            "Teacher",
            "ClinicAdmin",
            "SchoolAdmin"
        };

        private static readonly IReadOnlyList<string> IndividualRoles = new[]
        {
            "AutonomousProfessional",
            "Teacher"
        };

        private static readonly IReadOnlyList<string> EmpresaRoles = new[]
        {
            "SchoolAdmin"
        };

        public IReadOnlyList<string> ManagedRoles => ManagedRolesList;

        public IReadOnlyList<string> RolesFor(PlanType planType)
        {
            return planType switch
            {
                PlanType.Standard or PlanType.Golden => IndividualRoles,
                PlanType.Empresa => EmpresaRoles,
                PlanType.Publico => throw new ArgumentException(
                    "O plano Público não possui provisionamento de roles de assinatura privada.",
                    nameof(planType)),
                _ => throw new ArgumentOutOfRangeException(nameof(planType), planType, "Tipo de plano desconhecido.")
            };
        }
    }
}
