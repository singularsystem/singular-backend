using Microsoft.AspNetCore.Identity;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Statistics;
using SingularSystem.Extensions;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    public sealed class DashboardTenantReader : IDashboardTenantReader
    {
        private readonly ITenantProfessionalConfigService _configService;
        private readonly UserManager<ApplicationUser> _userManager;

        public DashboardTenantReader(
            ITenantProfessionalConfigService configService,
            UserManager<ApplicationUser> userManager)
        {
            _configService = configService;
            _userManager = userManager;
        }

        public async Task<IReadOnlyDictionary<ProfessionalArea, int>> GetActiveAreaCountsAsync(string tenantId, string? sex)
        {
            var result = new Dictionary<ProfessionalArea, int>();
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                return result;
            }

            var config = await _configService.GetEffectiveAsync(tenantId);

            var areas = new (ProfessionalArea Area, string Role, bool Enabled)[]
            {
                (ProfessionalArea.Psychologist, "Psychologist", config.PsychologistEnabled),
                (ProfessionalArea.Psychopedagogue, "Psychopedagogue", config.PsychopedagogueEnabled),
                (ProfessionalArea.SocialWork, "SocialWork", config.SocialWorkEnabled),
            };

            foreach (var (area, role, enabled) in areas)
            {
                var usersInRole = await _userManager.GetUsersInRoleAsync(role);
                var activeTenantUsers = usersInRole
                    .Where(u => u.TenantId == tenantId && u.IsActive)
                    .ToList();

                if (!enabled && activeTenantUsers.Count == 0)
                {
                    continue;
                }

                var count = string.IsNullOrEmpty(sex)
                    ? activeTenantUsers.Count
                    : activeTenantUsers.Count(u => u.Sex.GetDisplayName() == sex);

                result[area] = count;
            }

            return result;
        }

        public async Task<string?> GetOwnerFullNameAsync(string tenantId)
        {
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                return null;
            }

            var owner = await _userManager.FindByIdAsync(tenantId);
            return owner?.FullName;
        }
    }
}
