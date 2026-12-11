using System.Collections.Generic;
using SingularSystem.Domain.Plans.Enums;

namespace SingularSystem.Domain.Plans
{
    public interface IRoleProvisioningRule
    {
        IReadOnlyList<string> ManagedRoles { get; }

        /// <summary>
        /// Regra pura usada pelo ProvisioningService (webhook) e pela criação/troca manual no Painel_Admin:
        /// Standard e Golden => AutonomousProfessional, Teacher (titular com TenantId nulo);
        /// Empresa => SchoolAdmin; Publico lança ArgumentException.
        /// </summary>
        IReadOnlyList<string> RolesFor(PlanType planType);
    }
}
