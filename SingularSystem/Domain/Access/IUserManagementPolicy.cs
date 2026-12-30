using System.Collections.Generic;
using SingularSystem.Models.Entities;

namespace SingularSystem.Domain.Access
{
    public interface IUserManagementPolicy
    {
        bool CanAssignRole(IList<string> callerRoles, string targetRole);

        bool CanManageUser(
            ApplicationUser caller,
            IList<string> callerRoles,
            ApplicationUser targetUser,
            IList<string> targetRoles,
            bool targetHasPrivateSubscription);
    }
}
