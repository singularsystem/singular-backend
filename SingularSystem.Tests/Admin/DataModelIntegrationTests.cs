using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Migrations;
using SingularSystem.Models.Entities;
using Xunit;

namespace SingularSystem.Tests.Admin
{
    public sealed class DataModelIntegrationTests
    {
        private static (SqliteConnection Conn, DbContextOptions<AppDbContext> Options) CreateSqliteOptions()
        {
            var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(conn)
                .Options;
            return (conn, options);
        }

        [Fact]
        public async Task ConcurrencyStampInterceptor_rotates_token_on_add_and_modify_and_detects_conflict()
        {
            var (conn, options) = CreateSqliteOptions();
            await using var _ = conn;

            await using (var setup = new AppDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
            }

            var subId = Guid.NewGuid();
            Guid stampAfterAdd;

            await using (var ctx1 = new AppDbContext(options))
            {
                var sub = new PlanSubscription
                {
                    ID = subId,
                    TenantId = "11111111-1111-1111-1111-111111111111",
                    PlanType = PlanType.Standard,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = 5,
                    MaxUsers = 0,
                    StartDate = DateTime.UtcNow,
                    CreatedAt = DateTime.UtcNow
                };
                ctx1.PlanSubscriptions.Add(sub);
                await ctx1.SaveChangesAsync();

                Assert.NotEqual(Guid.Empty, sub.ConcurrencyStamp);
                stampAfterAdd = sub.ConcurrencyStamp;
            }

            Guid stampAfterModify;
            await using (var ctx2 = new AppDbContext(options))
            await using (var ctxStale = new AppDbContext(options))
            {
                var sub2 = await ctx2.PlanSubscriptions.FirstAsync(s => s.ID == subId);
                var subStale = await ctxStale.PlanSubscriptions.FirstAsync(s => s.ID == subId);

                sub2.QuotaDocuments = 10;
                await ctx2.SaveChangesAsync();
                stampAfterModify = sub2.ConcurrencyStamp;

                Assert.NotEqual(stampAfterAdd, stampAfterModify);
                Assert.NotEqual(Guid.Empty, stampAfterModify);

                subStale.QuotaDocuments = 20;
                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => ctxStale.SaveChangesAsync());
            }
        }

        [Fact]
        public async Task AdminAuditImmutabilityInterceptor_rejects_update_and_delete_and_preserves_row()
        {
            var (conn, options) = CreateSqliteOptions();
            await using var _ = conn;

            var eventId = Guid.NewGuid();
            await using (var ctx = new AppDbContext(options))
            {
                await ctx.Database.EnsureCreatedAsync();
                ctx.AdminAuditEvents.Add(new AdminAuditEvent
                {
                    Id = eventId,
                    OccurredAtUtc = DateTime.UtcNow,
                    ActorUserId = "admin-1",
                    ActorEmail = "admin@singularsystem.com.br",
                    TenantId = "11111111-1111-1111-1111-111111111111",
                    Action = "Suspend",
                    BeforeJson = "{\"status\":\"Active\"}",
                    AfterJson = "{\"status\":\"Suspended\"}",
                    Reason = "Teste de imutabilidade na tabela de auditoria.",
                    CorrelationId = "corr-1"
                });
                await ctx.SaveChangesAsync();
            }

            // Attempt Update
            await using (var ctxUpdate = new AppDbContext(options))
            {
                var existing = await ctxUpdate.AdminAuditEvents.FirstAsync(e => e.Id == eventId);
                existing.Reason = "Motivo adulterado que deve falhar.";
                await Assert.ThrowsAsync<InvalidOperationException>(() => ctxUpdate.SaveChangesAsync());
            }

            // Attempt Remove
            await using (var ctxDelete = new AppDbContext(options))
            {
                var existing = await ctxDelete.AdminAuditEvents.FirstAsync(e => e.Id == eventId);
                ctxDelete.AdminAuditEvents.Remove(existing);
                await Assert.ThrowsAsync<InvalidOperationException>(() => ctxDelete.SaveChangesAsync());
            }

            // Verify table still holds original untouched record
            await using (var ctxVerify = new AppDbContext(options))
            {
                var stored = await ctxVerify.AdminAuditEvents.AsNoTracking().SingleAsync(e => e.Id == eventId);
                Assert.Equal("Teste de imutabilidade na tabela de auditoria.", stored.Reason);
            }
        }

        [Fact]
        public async Task AddAdminPanelModule5_migration_is_additive_and_preserves_existing_data()
        {
            // 1. Inspect migration Up() operations: strictly additive
            var migration = new AddAdminPanelModule5();
            var upMethod = typeof(AddAdminPanelModule5).GetMethod("Up", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var upBuilder = new MigrationBuilder("Microsoft.EntityFrameworkCore.SqlServer");
            upMethod.Invoke(migration, new object[] { upBuilder });

            Assert.Empty(upBuilder.Operations.OfType<DropColumnOperation>());
            Assert.Empty(upBuilder.Operations.OfType<DropTableOperation>());

            var addCols = upBuilder.Operations.OfType<AddColumnOperation>().ToList();
            Assert.Single(addCols);
            Assert.Equal("PlanSubscriptions", addCols[0].Table);
            Assert.Equal("ConcurrencyStamp", addCols[0].Name);

            var createTables = upBuilder.Operations.OfType<CreateTableOperation>().Select(t => t.Name).ToHashSet();
            Assert.Equal(new[] { "AdminAuditEvents", "AdminIdempotencyKeys" }, createTables.OrderBy(x => x).ToArray());

            // 2. Validate on clean database and database seeded with Tenant_Teste + Module 4 tables
            var (conn, options) = CreateSqliteOptions();
            await using var _ = conn;

            await using (var ctx = new AppDbContext(options))
            {
                await ctx.Database.EnsureCreatedAsync();

                var testTenants = new[]
                {
                    ("11111111-1111-1111-1111-111111111111", PlanType.Standard, SubscriptionStatus.Active, 5, 0),
                    ("22222222-2222-2222-2222-222222222222", PlanType.Standard, SubscriptionStatus.PastDue, 5, 0),
                    ("33333333-3333-3333-3333-333333333333", PlanType.Standard, SubscriptionStatus.Suspended, 5, 0),
                    ("44444444-4444-4444-4444-444444444444", PlanType.Golden, SubscriptionStatus.Active, 0, 0),
                    ("55555555-5555-5555-5555-555555555555", PlanType.Empresa, SubscriptionStatus.Active, 0, 3),
                    ("99999999-9999-9999-9999-999999999999", PlanType.Standard, SubscriptionStatus.Active, 5, 0),
                };

                foreach (var (tid, plan, status, quota, maxUsers) in testTenants)
                {
                    ctx.PlanSubscriptions.Add(new PlanSubscription
                    {
                        ID = Guid.NewGuid(),
                        TenantId = tid,
                        PlanType = plan,
                        Status = status,
                        QuotaDocuments = quota,
                        MaxUsers = maxUsers,
                        StartDate = DateTime.UtcNow.AddDays(-10),
                        CreatedAt = DateTime.UtcNow.AddDays(-10)
                    });
                }

                ctx.TenantProfessionalConfigs.Add(new TenantProfessionalConfig
                {
                    Id = Guid.NewGuid(),
                    TenantId = "55555555-5555-5555-5555-555555555555",
                    PsychologistEnabled = true,
                    PsychopedagogueEnabled = true,
                    SocialWorkEnabled = false,
                    UpdatedAt = DateTime.UtcNow
                });

                ctx.CheckoutAuditEvents.Add(new CheckoutAuditEvent
                {
                    Id = Guid.NewGuid(),
                    ReceivedAtUtc = DateTime.UtcNow,
                    Gateway = "Kiwify",
                    ExternalOrderId = "ord-seed-1",
                    EventType = "order_approved",
                    Result = CheckoutAuditEvent.ResultAceito,
                    EncryptedPayload = new byte[] { 1, 2, 3 }
                });

                await ctx.SaveChangesAsync();

                Assert.Equal(6, await ctx.PlanSubscriptions.CountAsync());
                Assert.Equal(1, await ctx.TenantProfessionalConfigs.CountAsync());
                Assert.Equal(3, await ctx.CheckoutProductPlanMaps.CountAsync());
                Assert.Equal(1, await ctx.CheckoutAuditEvents.CountAsync());
                Assert.Equal(0, await ctx.AdminAuditEvents.CountAsync());
                Assert.Equal(0, await ctx.AdminIdempotencyKeys.CountAsync());
            }
        }

        [Fact]
        public void No_ExecuteUpdateAsync_updates_PlanSubscriptions_without_ConcurrencyStamp()
        {
            var baseDir = AppContext.BaseDirectory;
            var projectDir = Path.GetFullPath(Path.Combine(baseDir, "../../../../../singular-backend/SingularSystem"));
            Assert.True(Directory.Exists(projectDir), $"Diretório não encontrado: {projectDir}");

            var csFiles = Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                         && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                         && !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}"))
                .ToList();

            var violations = new List<string>();
            var pattern = new Regex(@"PlanSubscriptions[\s\S]{0,400}?ExecuteUpdateAsync", RegexOptions.Compiled);

            foreach (var file in csFiles)
            {
                var content = System.IO.File.ReadAllText(file);
                foreach (Match m in pattern.Matches(content))
                {
                    if (!m.Value.Contains("ConcurrencyStamp", StringComparison.Ordinal))
                    {
                        violations.Add(Path.GetRelativePath(projectDir, file));
                    }
                }
            }

            Assert.Empty(violations);
        }
    }
}
