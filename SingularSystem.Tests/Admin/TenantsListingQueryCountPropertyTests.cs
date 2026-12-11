using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Models.Entities;
using SingularSystem.Services;

namespace SingularSystem.Tests.Admin
{
    public sealed class TenantsListingQueryCountPropertyTests
    {
        private sealed class CountingCommandInterceptor : DbCommandInterceptor
        {
            public int CommandCount { get; private set; }
            public void Reset() => CommandCount = 0;

            public override InterceptionResult<DbDataReader> ReaderExecuting(
                DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
            {
                CommandCount++;
                return base.ReaderExecuting(command, eventData, result);
            }

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            {
                CommandCount++;
                return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
            }
        }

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

        private static int MeasureQueryCountForTenants(int count, int pageSize)
        {
            using var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();

            var interceptor = new CountingCommandInterceptor();
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(conn)
                .AddInterceptors(interceptor)
                .Options;

            using var db = new AppDbContext(options);
            db.Database.EnsureCreated();

            var baseDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < count; i++)
            {
                var tid = $"t-q-{i:D3}";
                db.Users.Add(new ApplicationUser
                {
                    Id = tid,
                    UserName = $"{tid}@ex.com",
                    NormalizedUserName = $"{tid}@EX.COM",
                    Email = $"{tid}@ex.com",
                    NormalizedEmail = $"{tid}@EX.COM",
                    FullName = $"Owner {i}",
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
                    PlanType = PlanType.Standard,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = 5,
                    MaxUsers = 0,
                    StartDate = baseDate.AddMinutes(i),
                    CreatedAt = baseDate
                });
                db.Students.Add(new Student
                {
                    ID = Guid.NewGuid(),
                    TenantId = tid,
                    FullName = $"Student {i}",
                    Address = "Rua Teste",
                    State = "SP",
                    City = "São Paulo",
                    NameOfPersonResponsible = "Responsável",
                    DateOfBirth = new DateTime(2015, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    IsActive = true,
                    CreatedAt = baseDate
                });
            }
            db.SaveChanges();

            interceptor.Reset();
            var reader = new PlatformTenantReader(db, new StubProfConfigService(), new AdminAuditService(db));
            var (items, _) = reader.ListAsync(null, null, null, 1, pageSize).GetAwaiter().GetResult();
            if (items.Count != Math.Min(count, pageSize))
            {
                return -1;
            }
            return interceptor.CommandCount;
        }

        // Feature: modulo-5-painel-admin-plataforma, Property 2: Listagem de tenants não emite uma consulta por item
        // Validates: Requirements 3.8
        [Property(MaxTest = 100)]
        public Property ListAsync_executes_constant_O1_SQL_queries_regardless_of_page_size(PositiveInt extraTenantsSeed)
        {
            // Compare page of 5 tenants vs page of 50 tenants (plus optional extra tenants)
            var smallCount = 5;
            var largeCount = 50 + (extraTenantsSeed.Get % 10);

            var queriesFor5 = MeasureQueryCountForTenants(smallCount, 5);
            var queriesFor50 = MeasureQueryCountForTenants(largeCount, 50);

            var constantO1 = queriesFor5 > 0 && queriesFor5 <= 5 && queriesFor5 == queriesFor50;
            return constantO1.ToProperty()
                .Label($"queriesFor5={queriesFor5}, queriesFor50={queriesFor50} (largeCount={largeCount})");
        }
    }
}
