using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Migrations;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.Provisioning
{
    public sealed class RolesAndMigrationUnitTests
    {
        [Fact]
        public async Task Provisioning_assigns_expected_roles_and_upgrade_standard_to_empresa_replaces_managed_roles()
        {
            using var harness = new CheckoutTestHarness();

            // 1. Standard -> AutonomousProfessional + Teacher
            var std = await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-unit-std",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = "std@exemplo.com",
                BuyerName = "Prof Standard",
                ProductId = "kiwify-plan-standard"
            });
            await harness.Db.SaveChangesAsync();

            var stdUser = (await harness.UserManager.FindByIdAsync(std.UserId))!;
            var stdRoles = await harness.UserManager.GetRolesAsync(stdUser);
            Assert.Equal(new[] { "AutonomousProfessional", "Teacher" }, stdRoles.OrderBy(r => r).ToArray());

            // 2. Golden -> AutonomousProfessional + Teacher
            var gld = await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-unit-gld",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = "gld@exemplo.com",
                BuyerName = "Prof Golden",
                ProductId = "kiwify-plan-golden"
            });
            await harness.Db.SaveChangesAsync();

            var gldUser = (await harness.UserManager.FindByIdAsync(gld.UserId))!;
            var gldRoles = await harness.UserManager.GetRolesAsync(gldUser);
            Assert.Equal(new[] { "AutonomousProfessional", "Teacher" }, gldRoles.OrderBy(r => r).ToArray());

            // 3. Empresa -> SchoolAdmin
            var emp = await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-unit-emp",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = "emp@exemplo.com",
                BuyerName = "Gestor Empresa",
                ProductId = "kiwify-plan-empresa",
                MaxUsers = 5
            });
            await harness.Db.SaveChangesAsync();

            var empUser = (await harness.UserManager.FindByIdAsync(emp.UserId))!;
            var empRoles = await harness.UserManager.GetRolesAsync(empUser);
            Assert.Equal(new[] { "SchoolAdmin" }, empRoles.ToArray());

            // 4. Upgrade Standard -> Empresa remove Teacher e AutonomousProfessional e atribui SchoolAdmin
            await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-unit-upgrade-emp",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = "std@exemplo.com",
                BuyerName = "Prof Standard",
                ProductId = "kiwify-plan-empresa",
                MaxUsers = 8
            });
            await harness.Db.SaveChangesAsync();

            var upgradedRoles = await harness.UserManager.GetRolesAsync(stdUser);
            Assert.Equal(new[] { "SchoolAdmin" }, upgradedRoles.ToArray());
        }

        [Fact]
        public async Task Migration_Roles_Checkout_fixes_legacy_users_idempotently_and_preserves_unsubscribed_with_opaque_log()
        {
            // Task 1.8 & Task 1.9(b): Banco legado com ClinicAdmin, AutonomousProfessional com Standard e sem assinatura
            using var harness = new CheckoutTestHarness();

            // Simula estado pré-migration no CheckoutProductPlanMap
            var maps = await harness.Db.CheckoutProductPlanMaps.ToListAsync();
            foreach (var m in maps)
            {
                m.Role = m.PlanType == PlanType.Empresa ? "ClinicAdmin" : "AutonomousProfessional";
            }
            await harness.Db.SaveChangesAsync();

            await harness.RoleManager.CreateAsync(new IdentityRole("ClinicAdmin"));
            await harness.RoleManager.CreateAsync(new IdentityRole("AutonomousProfessional"));
            await harness.RoleManager.CreateAsync(new IdentityRole("Psychologist"));

            var clinicUser = CreateUser("u-clinic-1", "clinica.legada@exemplo.com");
            var stdAutoUser = CreateUser("u-auto-std", "autonomo.standard@exemplo.com");
            var noSubAutoUser = CreateUser("u-auto-nosub", "autonomo.semassinatura@exemplo.com");

            await harness.UserManager.CreateAsync(clinicUser);
            await harness.UserManager.AddToRoleAsync(clinicUser, "ClinicAdmin");
            await harness.UserManager.AddToRoleAsync(clinicUser, "Psychologist"); // extra preservada

            await harness.UserManager.CreateAsync(stdAutoUser);
            await harness.UserManager.AddToRoleAsync(stdAutoUser, "AutonomousProfessional");

            await harness.UserManager.CreateAsync(noSubAutoUser);
            await harness.UserManager.AddToRoleAsync(noSubAutoUser, "AutonomousProfessional");

            harness.Db.PlanSubscriptions.Add(new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = stdAutoUser.Id,
                PlanType = PlanType.Standard,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 5,
                MaxUsers = 0,
                StartDate = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow
            });
            await harness.Db.SaveChangesAsync();

            // 1ª execução da migration SQL
            await harness.Db.Database.ExecuteSqlRawAsync(Migration_Roles_Checkout.SqliteUserRolesFixSql);

            // 2ª execução (idempotência)
            await harness.Db.Database.ExecuteSqlRawAsync(Migration_Roles_Checkout.SqliteUserRolesFixSql);

            var clinicRoles = (await harness.UserManager.GetRolesAsync(clinicUser)).OrderBy(r => r).ToArray();
            var stdAutoRoles = (await harness.UserManager.GetRolesAsync(stdAutoUser)).OrderBy(r => r).ToArray();
            var noSubRoles = (await harness.UserManager.GetRolesAsync(noSubAutoUser)).OrderBy(r => r).ToArray();

            Assert.Equal(new[] { "Psychologist", "SchoolAdmin" }, clinicRoles);
            Assert.Equal(new[] { "AutonomousProfessional", "Teacher" }, stdAutoRoles);
            Assert.Equal(new[] { "AutonomousProfessional" }, noSubRoles);

            // CheckoutProductPlanMap corrigido
            var updatedMaps = await harness.Db.CheckoutProductPlanMaps.AsNoTracking().OrderBy(m => m.PlanType).ToListAsync();
            Assert.Equal("AutonomousProfessional,Teacher", updatedMaps[0].Role);
            Assert.Equal("AutonomousProfessional,Teacher", updatedMaps[1].Role);
            Assert.Equal("SchoolAdmin", updatedMaps[2].Role);

            // Log opaco para usuário sem assinatura (sem e-mail em texto claro e sem duplicação após 2 execuções)
            var skippedLogs = await harness.Db.Logs.AsNoTracking()
                .Where(l => l.Source == "Migration_Roles_Checkout" && l.Action == "SkippedNoSubscription")
                .ToListAsync();
            Assert.Single(skippedLogs);
            Assert.Contains(noSubAutoUser.Id, skippedLogs[0].Message);
            Assert.DoesNotContain(noSubAutoUser.Email!, skippedLogs[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(noSubAutoUser.Email!, skippedLogs[0].Details, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Fresh_database_from_scratch_has_correct_CheckoutProductPlanMap_seed_values()
        {
            // Task 1.9(a): Banco novo criado do zero já nasce com os valores atualizados
            await using var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
            await using var ctx = new AppDbContext(options);
            await ctx.Database.EnsureCreatedAsync();

            var maps = await ctx.CheckoutProductPlanMaps.AsNoTracking().OrderBy(m => m.PlanType).ToListAsync();
            Assert.Equal(3, maps.Count);
            Assert.Equal("AutonomousProfessional,Teacher", maps[0].Role);
            Assert.Equal("AutonomousProfessional,Teacher", maps[1].Role);
            Assert.Equal("SchoolAdmin", maps[2].Role);

            // Executar SQL da migration em banco vazio não tem efeito e não lança erro
            await ctx.Database.ExecuteSqlRawAsync(Migration_Roles_Checkout.SqliteUserRolesFixSql);
            Assert.Equal(0, await ctx.UserRoles.CountAsync());
        }

        [Fact]
        public void Migration_Roles_Checkout_Down_only_restores_Empresa_mapping_and_matches_HasData_and_snapshot()
        {
            var migration = new Migration_Roles_Checkout();
            var downMethod = typeof(Migration_Roles_Checkout).GetMethod("Down", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var upMethod = typeof(Migration_Roles_Checkout).GetMethod("Up", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var downBuilder = new MigrationBuilder("Microsoft.EntityFrameworkCore.SqlServer");
            downMethod.Invoke(migration, new object[] { downBuilder });

            // Down deve conter exatamente 1 UpdateData (apenas linha Empresa -> ClinicAdmin) e nenhum SQL revertendo usuários
            Assert.Single(downBuilder.Operations);
            var updateOp = Assert.IsType<UpdateDataOperation>(downBuilder.Operations[0]);
            Assert.Equal("CheckoutProductPlanMap", updateOp.Table);
            Assert.Equal(new Guid("c4000001-0000-4000-8000-000000000003"), updateOp.KeyValues[0, 0]);
            Assert.Equal("ClinicAdmin", updateOp.Values[0, 0]);

            // Up contém os 3 UpdateData + SQL
            var upBuilder = new MigrationBuilder("Microsoft.EntityFrameworkCore.SqlServer");
            upMethod.Invoke(migration, new object[] { upBuilder });
            var upUpdates = upBuilder.Operations.OfType<UpdateDataOperation>().ToList();
            Assert.Equal(3, upUpdates.Count);
            Assert.Equal("AutonomousProfessional,Teacher", upUpdates[0].Values[0, 0]);
            Assert.Equal("AutonomousProfessional,Teacher", upUpdates[1].Values[0, 0]);
            Assert.Equal("SchoolAdmin", upUpdates[2].Values[0, 0]);

            // Resolver padrão concorda com HasData e migration
            Assert.Equal("AutonomousProfessional,Teacher", CheckoutProductPlanResolver.BuildDefaultForPlan("Kiwify", "p1", PlanType.Standard).Role);
            Assert.Equal("AutonomousProfessional,Teacher", CheckoutProductPlanResolver.BuildDefaultForPlan("Kiwify", "p2", PlanType.Golden).Role);
            Assert.Equal("SchoolAdmin", CheckoutProductPlanResolver.BuildDefaultForPlan("Kiwify", "p3", PlanType.Empresa).Role);

            // Snapshot concorda com os mesmos 3 valores
            var snapshotPath = FindRepoFile("SingularSystem", "Migrations", "AppDbContextModelSnapshot.cs");
            var snapshotText = System.IO.File.ReadAllText(snapshotPath);
            Assert.Contains("ProductId = \"kiwify-plan-standard\"", snapshotText);
            Assert.Contains("Role = \"AutonomousProfessional,Teacher\"", snapshotText);
            Assert.Contains("ProductId = \"kiwify-plan-empresa\"", snapshotText);
            Assert.Contains("Role = \"SchoolAdmin\"", snapshotText);
        }

        private static ApplicationUser CreateUser(string id, string email) => new()
        {
            Id = id,
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            FullName = id,
            TenantId = id,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            DateOfBirth = new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Sex = Sex.None,
            Address = string.Empty,
            City = string.Empty,
            State = string.Empty
        };

        private static string FindRepoFile(params string[] segments)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var candidate = Path.Combine(new[] { dir.FullName }.Concat(segments).ToArray());
                if (System.IO.File.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
            throw new FileNotFoundException($"Arquivo não encontrado: {Path.Combine(segments)}");
        }
    }
}
