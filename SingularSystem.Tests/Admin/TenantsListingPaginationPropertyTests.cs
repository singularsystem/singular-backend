using System;
using System.Collections.Generic;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Models.Entities;
using SingularSystem.Services;

namespace SingularSystem.Tests.Admin
{
    public sealed class TenantsListingPaginationPropertyTests
    {
        private sealed class StubProfConfigService : ITenantProfessionalConfigService
        {
            public Task<ProfessionalConfigDto> GetEffectiveAsync(string tenantId)
                => Task.FromResult(new ProfessionalConfigDto(true, true, false));
            public Task<ProfessionalConfigUpdateResult> UpdateBySchoolAdminAsync(string tenantId, string callerId, bool psychologistEnabled, bool psychopedagogueEnabled, bool? socialWorkEnabled)
                => throw new NotImplementedException();
            public Task<ProfessionalConfigDto> UpdateByAdminAsync(string tenantId, string callerId, bool psychologistEnabled, bool psychopedagogueEnabled, bool socialWorkEnabled)
                => throw new NotImplementedException();
            public Task<bool> IsTypeEnabledAsync(string tenantId, string type)
                => Task.FromResult(true);
        }

        // Feature: modulo-5-painel-admin-plataforma, Property 1: Paginação de tenants não perde nem duplica itens
        // Validates: Requirements 3.10
        [Property(MaxTest = 100)]
        public Property Pagination_returns_all_tenants_without_duplicates_or_gaps(
            PositiveInt countSeed,
            PositiveInt pageSizeSeed)
        {
            var tenantCount = countSeed.Get % 65; // 0..64 tenants
            var pageSize = (pageSizeSeed.Get % 50) + 1; // 1..50

            using var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
            using var db = new AppDbContext(options);
            db.Database.EnsureCreated();

            var expectedIds = new List<string>();
            var baseDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            for (var i = 0; i < tenantCount; i++)
            {
                var tid = $"tenant-{i:D4}";
                expectedIds.Add(tid);

                db.Users.Add(new ApplicationUser
                {
                    Id = tid,
                    UserName = $"{tid}@exemplo.com",
                    NormalizedUserName = $"{tid}@EXEMPLO.COM",
                    Email = $"{tid}@exemplo.com",
                    NormalizedEmail = $"{tid}@EXEMPLO.COM",
                    FullName = $"Titular {i}",
                    IsActive = true,
                    CreatedAt = baseDate,
                    Address = string.Empty,
                    City = string.Empty,
                    State = string.Empty
                });

                db.PlanSubscriptions.Add(new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = tid,
                    PlanType = (PlanType)((i % 3) + 1),
                    Status = (SubscriptionStatus)((i % 4) + 1),
                    QuotaDocuments = i % 2 == 0 ? 5 : 0,
                    MaxUsers = 0,
                    StartDate = baseDate.AddDays(i % 10),
                    CreatedAt = baseDate.AddDays(i % 10)
                });
            }
            db.SaveChanges();

            var reader = new PlatformTenantReader(db, new StubProfConfigService(), new AdminAuditService(db));
            var collected = new List<TenantListItem>();
            int? reportedTotal = null;

            var totalPages = tenantCount == 0 ? 1 : (int)Math.Ceiling(tenantCount / (double)pageSize);
            for (var page = 1; page <= totalPages; page++)
            {
                var (items, total) = reader.ListAsync(null, null, null, page, pageSize).GetAwaiter().GetResult();
                reportedTotal ??= total;
                if (reportedTotal != total)
                {
                    return false.ToProperty().Label("Total changed across pages");
                }
                collected.AddRange(items);
            }

            var actualIds = collected.Select(x => x.TenantId).ToList();
            var distinctCount = actualIds.Distinct(StringComparer.Ordinal).Count();
            var sumMatches = collected.Count == tenantCount && reportedTotal == tenantCount;
            var exactSet = actualIds.OrderBy(x => x).SequenceEqual(expectedIds.OrderBy(x => x));

            return (sumMatches && distinctCount == tenantCount && exactSet).ToProperty()
                .Label($"count={tenantCount}, pageSize={pageSize}, collected={collected.Count}, total={reportedTotal}");
        }
    }
}
