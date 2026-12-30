using System;
using System.Collections.Generic;
using System.Linq;
using SingularSystem.Domain.Access;
using SingularSystem.Models;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    public sealed class UserManagementPolicy : IUserManagementPolicy
    {
        private static readonly HashSet<string> MunicipalAllowedRoles = new(StringComparer.OrdinalIgnoreCase)
        {
            "Secretary",
            "SocialWork",
            "Psychologist",
            "Psychopedagogue",
            "Teacher",
            "Coordinator",
            "Principal",
            "MunicipalManager"
        };

        private static readonly HashSet<string> PrivilegedOrPrivateRoles = new(StringComparer.OrdinalIgnoreCase)
        {
            "Admin",
            "SchoolAdmin",
            "AutonomousProfessional"
        };

        public bool CanAssignRole(IList<string> callerRoles, string targetRole)
        {
            if (callerRoles == null || string.IsNullOrWhiteSpace(targetRole))
                return false;

            if (callerRoles.Any(r => r.Equals("Admin", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (callerRoles.Any(r => r.Equals("MunicipalManager", StringComparison.OrdinalIgnoreCase)))
                return MunicipalAllowedRoles.Contains(targetRole.Trim());

            return false;
        }

        public bool CanManageUser(
            ApplicationUser caller,
            IList<string> callerRoles,
            ApplicationUser targetUser,
            IList<string> targetRoles,
            bool targetHasPrivateSubscription)
        {
            if (caller == null || targetUser == null || callerRoles == null)
                return false;

            if (string.Equals(caller.Id, targetUser.Id, StringComparison.Ordinal))
                return true;

            if (callerRoles.Any(r => r.Equals("Admin", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (!callerRoles.Any(r => r.Equals("MunicipalManager", StringComparison.OrdinalIgnoreCase)))
                return false;

            if (targetHasPrivateSubscription)
                return false;

            if (!string.IsNullOrEmpty(targetUser.TenantId))
                return false;

            if (targetRoles != null && targetRoles.Any(r => PrivilegedOrPrivateRoles.Contains(r)))
                return false;

            return Helpers.StateMatches(caller.State, targetUser.State)
                && Helpers.CityMatches(caller.City, targetUser.City);
        }
    }
}
