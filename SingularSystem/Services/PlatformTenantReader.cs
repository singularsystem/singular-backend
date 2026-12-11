using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    /// <summary>
    /// Modo_Plataforma: consulta cross-tenant explícita (nunca injeta nem lê ITenantContext do chamador).
    /// </summary>
    public sealed class PlatformTenantReader : IPlatformTenantReader
    {
        private readonly AppDbContext _db;
        private readonly ITenantProfessionalConfigService _professionalConfigService;
        private readonly IAdminAuditService _auditService;

        public PlatformTenantReader(
            AppDbContext db,
            ITenantProfessionalConfigService professionalConfigService,
            IAdminAuditService auditService)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _professionalConfigService = professionalConfigService ?? throw new ArgumentNullException(nameof(professionalConfigService));
            _auditService = auditService ?? throw new ArgumentNullException(nameof(auditService));
        }

        public async Task<(IReadOnlyList<TenantListItem> Items, int Total)> ListAsync(
            PlanType? plan,
            SubscriptionStatus? status,
            string? search,
            int page,
            int pageSize,
            CancellationToken cancellationToken = default)
        {
            var safePage = Math.Max(1, page);
            var safePageSize = Math.Clamp(pageSize, 1, 50);

            // Consulta 1: todas as assinaturas (apenas tenants com >= 1 PlanSubscription),
            // escolhendo a Assinatura_Corrente pela mesma regra de IPlanSubscriptionRepository.GetCurrentAsync.
            var allSubs = await _db.PlanSubscriptions
                .AsNoTracking()
                .Select(s => new
                {
                    s.TenantId,
                    s.PlanType,
                    s.Status,
                    s.QuotaDocuments,
                    s.MaxUsers,
                    s.StartDate,
                    s.EndDate,
                    s.CreatedAt,
                    s.ConcurrencyStamp,
                    s.ExternalPaymentId
                })
                .ToListAsync(cancellationToken);

            var currentByTenant = allSubs
                .GroupBy(s => s.TenantId)
                .Select(g => g
                    .OrderBy(s => s.Status == SubscriptionStatus.Active ? 0 : 1)
                    .ThenByDescending(s => s.StartDate)
                    .ThenByDescending(s => s.CreatedAt)
                    .First())
                .ToList();

            if (plan.HasValue)
            {
                currentByTenant = currentByTenant.Where(s => s.PlanType == plan.Value).ToList();
            }

            if (status.HasValue)
            {
                currentByTenant = currentByTenant.Where(s => s.Status == status.Value).ToList();
            }

            if (currentByTenant.Count == 0)
            {
                return (Array.Empty<TenantListItem>(), 0);
            }

            // Consulta 2: dados básicos dos titulares (IgnoreQueryFilters para incluir titulares inativos/suspensos).
            var candidateTenantIds = currentByTenant.Select(s => s.TenantId).ToList();
            var owners = await _db.Users
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(u => candidateTenantIds.Contains(u.Id))
                .Select(u => new { u.Id, u.FullName, u.Email })
                .ToDictionaryAsync(u => u.Id, cancellationToken);

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                currentByTenant = currentByTenant
                    .Where(s =>
                    {
                        owners.TryGetValue(s.TenantId, out var owner);
                        return s.TenantId.Contains(term, StringComparison.OrdinalIgnoreCase)
                            || (owner?.FullName is not null && owner.FullName.Contains(term, StringComparison.OrdinalIgnoreCase))
                            || (owner?.Email is not null && owner.Email.Contains(term, StringComparison.OrdinalIgnoreCase));
                    })
                    .ToList();
            }

            var total = currentByTenant.Count;
            if (total == 0)
            {
                return (Array.Empty<TenantListItem>(), 0);
            }

            var pageSubs = currentByTenant
                .OrderByDescending(s => s.StartDate)
                .ThenBy(s => s.TenantId, StringComparer.Ordinal)
                .Skip((safePage - 1) * safePageSize)
                .Take(safePageSize)
                .ToList();

            if (pageSubs.Count == 0)
            {
                return (Array.Empty<TenantListItem>(), total);
            }

            var pageTenantIds = pageSubs.Select(s => s.TenantId).ToList();

            // Consulta 3: contagem agrupada de alunos ativos (sem qualquer Dado_Clinico).
            var studentCounts = await _db.Students
                .AsNoTracking()
                .Where(s => s.IsActive && s.TenantId != null && pageTenantIds.Contains(s.TenantId))
                .GroupBy(s => s.TenantId!)
                .Select(g => new { TenantId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.TenantId, x => x.Count, cancellationToken);

            // Consulta 4: contagem agrupada de usuários subordinados ativos (mesmo critério de TenantUserService.CountActiveAsync).
            var userCounts = await _db.Users
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(u => u.IsActive && u.TenantId != null && pageTenantIds.Contains(u.TenantId) && u.Id != u.TenantId)
                .GroupBy(u => u.TenantId!)
                .Select(g => new { TenantId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.TenantId, x => x.Count, cancellationToken);

            var items = pageSubs.Select(s =>
            {
                owners.TryGetValue(s.TenantId, out var owner);
                studentCounts.TryGetValue(s.TenantId, out var usedStudents);
                userCounts.TryGetValue(s.TenantId, out var userCount);

                return new TenantListItem(
                    TenantId: s.TenantId,
                    OwnerName: owner?.FullName,
                    OwnerEmail: owner?.Email,
                    PlanType: s.PlanType,
                    Status: s.Status,
                    QuotaDocuments: s.QuotaDocuments,
                    UsedStudents: usedStudents,
                    MaxUsers: s.MaxUsers,
                    UserCount: userCount,
                    StartDate: s.StartDate,
                    EndDate: s.EndDate,
                    SubscriptionCreatedAt: s.CreatedAt,
                    ConcurrencyStamp: s.ConcurrencyStamp,
                    ExternalPaymentId: s.ExternalPaymentId);
            }).ToList();

            return (items, total);
        }

        public async Task<TenantDetail?> GetDetailAsync(
            string tenantId,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                return null;
            }

            var subs = await _db.PlanSubscriptions
                .AsNoTracking()
                .Where(s => s.TenantId == tenantId)
                .OrderByDescending(s => s.CreatedAt)
                .ToListAsync(cancellationToken);

            if (subs.Count == 0)
            {
                return null;
            }

            var currentSub = subs
                .OrderBy(s => s.Status == SubscriptionStatus.Active ? 0 : 1)
                .ThenByDescending(s => s.StartDate)
                .ThenByDescending(s => s.CreatedAt)
                .First();

            var usedStudents = await _db.Students
                .AsNoTracking()
                .CountAsync(s => s.IsActive && s.TenantId == tenantId, cancellationToken);

            // Projeção estritamente operacional (Req 4.2, 4.3, 15.1). IgnoreQueryFilters para expor IsActive.
            var rawUsers = await _db.Users
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(u => u.Id == tenantId || u.TenantId == tenantId)
                .OrderBy(u => u.Id == tenantId ? 0 : 1)
                .ThenByDescending(u => u.CreatedAt)
                .Select(u => new
                {
                    u.Id,
                    u.FullName,
                    u.Email,
                    u.IsActive,
                    u.CreatedAt
                })
                .ToListAsync(cancellationToken);

            var userIds = rawUsers.Select(u => u.Id).ToList();
            var userRolesLookup = userIds.Count == 0
                ? new Dictionary<string, IReadOnlyList<string>>()
                : (await (from ur in _db.UserRoles.AsNoTracking()
                          join r in _db.Roles.AsNoTracking() on ur.RoleId equals r.Id
                          where userIds.Contains(ur.UserId)
                          select new { ur.UserId, RoleName = r.Name ?? string.Empty })
                        .ToListAsync(cancellationToken))
                    .GroupBy(x => x.UserId)
                    .ToDictionary(
                        g => g.Key,
                        g => (IReadOnlyList<string>)g.Select(x => x.RoleName).OrderBy(n => n).ToList());

            var owner = rawUsers.FirstOrDefault(u => u.Id == tenantId);
            var activeSubordinateCount = rawUsers.Count(u => u.IsActive && u.Id != tenantId);

            var currentItem = new TenantListItem(
                TenantId: tenantId,
                OwnerName: owner?.FullName,
                OwnerEmail: owner?.Email,
                PlanType: currentSub.PlanType,
                Status: currentSub.Status,
                QuotaDocuments: currentSub.QuotaDocuments,
                UsedStudents: usedStudents,
                MaxUsers: currentSub.MaxUsers,
                UserCount: activeSubordinateCount,
                StartDate: currentSub.StartDate,
                EndDate: currentSub.EndDate,
                SubscriptionCreatedAt: currentSub.CreatedAt,
                ConcurrencyStamp: currentSub.ConcurrencyStamp,
                ExternalPaymentId: currentSub.ExternalPaymentId);

            var history = subs
                .Select(s => new PlanSubscriptionHistoryItem(
                    s.ID,
                    s.PlanType,
                    s.Status,
                    s.QuotaDocuments,
                    s.MaxUsers,
                    s.StartDate,
                    s.EndDate,
                    s.CreatedAt))
                .ToList();

            var users = rawUsers
                .Select(u => new TenantUserSummary(
                    UserId: u.Id,
                    FullName: u.FullName ?? string.Empty,
                    Email: u.Email ?? string.Empty,
                    Roles: userRolesLookup.TryGetValue(u.Id, out var r) ? r : Array.Empty<string>(),
                    IsActive: u.IsActive,
                    CreatedAt: u.CreatedAt))
                .ToList();

            var professionalConfig = await _professionalConfigService.GetEffectiveAsync(tenantId);
            var recentAuditEvents = await _auditService.GetRecentForTenantAsync(tenantId, 20, cancellationToken);

            return new TenantDetail(
                Current: currentItem,
                History: history,
                ProfessionalConfig: professionalConfig,
                Users: users,
                RecentAuditEvents: recentAuditEvents);
        }
    }
}
