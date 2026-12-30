using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace SingularSystem.Extensions
{
    public static class Seeders
    {
        public static async Task SeedRolesAsync(RoleManager<IdentityRole> roleManager)
        {
            var roles = new[]
            {
                "Admin",
                "Secretary",
                "SocialWork",
                "Psychologist",
                "Psychopedagogue",
                "Teacher",
                "Coordinator",
                "Principal",
                "MunicipalManager",
                "AutonomousProfessional",
                "SchoolAdmin"
            };

            foreach (var roleName in roles)
            {
                if (!await roleManager.RoleExistsAsync(roleName))
                {
                    await roleManager.CreateAsync(new IdentityRole(roleName));
                }
            }
        }

        public static async Task SeedAdminUserAsync(
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole> roleManager)
        {
            if (!await roleManager.RoleExistsAsync("Admin"))
            {
                await roleManager.CreateAsync(new IdentityRole("Admin"));
            }

            // Req 2.7: e-mail legado removido. Se credenciais forem fornecidas por
            // variáveis de ambiente de provisionamento, cria o admin operacional da Singular.
            var adminEmail = Environment.GetEnvironmentVariable("ADMIN_SEED_EMAIL");
            var adminPassword = Environment.GetEnvironmentVariable("ADMIN_SEED_PASSWORD");

            if (!string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword))
            {
                var adminUser = await userManager.FindByEmailAsync(adminEmail);
                if (adminUser == null)
                {
                    adminUser = new ApplicationUser
                    {
                        UserName = adminEmail,
                        Email = adminEmail,
                        EmailConfirmed = true,
                        FullName = "Admin Singular",
                        Sex = Helpers.GetEnumValueFromDisplayName<Sex>("Outro"),
                        DateOfBirth = DateTime.Parse("1980-01-01"),
                        Address = "",
                        City = "",
                        State = ""
                    };

                    var result = await userManager.CreateAsync(adminUser, adminPassword);
                    if (result.Succeeded)
                    {
                        await userManager.AddToRoleAsync(adminUser, "Admin");
                    }
                }
            }
        }

        public static async Task SeedModule3TestDataAsync(
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole> roleManager,
            AppDbContext db)
        {
            const string password = "Teste@123";

            // 1. User Standard Ativo
            const string standardEmail = "standard@singularsystem.com.br";
            var standardUser = await userManager.FindByEmailAsync(standardEmail);
            if (standardUser == null)
            {
                standardUser = new ApplicationUser
                {
                    Id = "11111111-1111-1111-1111-111111111111",
                    UserName = standardEmail,
                    Email = standardEmail,
                    EmailConfirmed = true,
                    FullName = "Prof. Lucas Standard (Ativo)",
                    DateOfBirth = DateTime.Parse("1985-05-12"),
                    Sex = Sex.Male,
                    Address = "Rua das Flores, 100",
                    City = "São Paulo",
                    State = "SP",
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true
                };
                var res = await userManager.CreateAsync(standardUser, password);
                if (res.Succeeded)
                {
                    await userManager.AddToRolesAsync(standardUser, new[] { "Teacher", "AutonomousProfessional" });
                }
            }

            var stdSub = await db.PlanSubscriptions.FirstOrDefaultAsync(s => s.TenantId == "11111111-1111-1111-1111-111111111111");
            if (stdSub == null)
            {
                db.PlanSubscriptions.Add(new Domain.Plans.PlanSubscription
                {
                    ID = Guid.Parse("a1111111-1111-1111-1111-111111111111"),
                    TenantId = "11111111-1111-1111-1111-111111111111",
                    PlanType = Domain.Plans.Enums.PlanType.Standard,
                    Status = Domain.Plans.Enums.SubscriptionStatus.Active,
                    QuotaDocuments = 5,
                    MaxUsers = 0,
                    ExternalPaymentId = "pay_std_active_001",
                    StartDate = DateTime.UtcNow,
                    EndDate = DateTime.UtcNow.AddDays(30),
                    CreatedAt = DateTime.UtcNow
                });
            }

            // 4 Alunos iniciais de Lucas Standard
            if (!await db.Students.AnyAsync(s => s.TenantId == "11111111-1111-1111-1111-111111111111"))
            {
                db.Students.AddRange(
                    new Student
                    {
                        ID = Guid.Parse("11111111-aaaa-1111-1111-111111111111"),
                        FullName = "Enzo Gabriel da Silva",
                        Sex = Sex.Male,
                        DateOfBirth = DateTime.Parse("2016-03-10"),
                        Address = "Rua Alfa, 10",
                        State = "SP",
                        City = "São Paulo",
                        Serie = Serie.SecondYear,
                        NameOfPersonResponsible = "Maria Silva",
                        TenantId = "11111111-1111-1111-1111-111111111111",
                        CreatedAt = DateTime.UtcNow,
                        IsActive = true
                    },
                    new Student
                    {
                        ID = Guid.Parse("11111111-aaaa-1111-1111-222222222222"),
                        FullName = "Valentina Costa",
                        Sex = Sex.Female,
                        DateOfBirth = DateTime.Parse("2015-07-22"),
                        Address = "Rua Beta, 20",
                        State = "SP",
                        City = "São Paulo",
                        Serie = Serie.ThirdYear,
                        NameOfPersonResponsible = "Carlos Costa",
                        TenantId = "11111111-1111-1111-1111-111111111111",
                        CreatedAt = DateTime.UtcNow,
                        IsActive = true
                    },
                    new Student
                    {
                        ID = Guid.Parse("11111111-aaaa-1111-1111-333333333333"),
                        FullName = "Bernardo Lima",
                        Sex = Sex.Male,
                        DateOfBirth = DateTime.Parse("2014-11-05"),
                        Address = "Rua Gama, 30",
                        State = "SP",
                        City = "São Paulo",
                        Serie = Serie.FourthYear,
                        NameOfPersonResponsible = "Ana Lima",
                        TenantId = "11111111-1111-1111-1111-111111111111",
                        CreatedAt = DateTime.UtcNow,
                        IsActive = true
                    },
                    new Student
                    {
                        ID = Guid.Parse("11111111-aaaa-1111-1111-444444444444"),
                        FullName = "Helena Souza",
                        Sex = Sex.Female,
                        DateOfBirth = DateTime.Parse("2016-01-18"),
                        Address = "Rua Delta, 40",
                        State = "SP",
                        City = "São Paulo",
                        Serie = Serie.SecondYear,
                        NameOfPersonResponsible = "Fernanda Souza",
                        TenantId = "11111111-1111-1111-1111-111111111111",
                        CreatedAt = DateTime.UtcNow,
                        IsActive = true
                    }
                );
            }

            // 2. User Standard Inadimplente (PastDue)
            const string pastDueEmail = "standard.pastdue@singularsystem.com.br";
            var pastDueUser = await userManager.FindByEmailAsync(pastDueEmail);
            if (pastDueUser == null)
            {
                pastDueUser = new ApplicationUser
                {
                    Id = "22222222-2222-2222-2222-222222222222",
                    UserName = pastDueEmail,
                    Email = pastDueEmail,
                    EmailConfirmed = true,
                    FullName = "Prof. Marcos Standard (Inadimplente - PastDue)",
                    DateOfBirth = DateTime.Parse("1982-08-14"),
                    Sex = Sex.Male,
                    Address = "Av. Paulista, 1500",
                    City = "São Paulo",
                    State = "SP",
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true
                };
                var res = await userManager.CreateAsync(pastDueUser, password);
                if (res.Succeeded)
                {
                    await userManager.AddToRolesAsync(pastDueUser, new[] { "Teacher", "AutonomousProfessional" });
                }
            }

            var pastDueSub = await db.PlanSubscriptions.FirstOrDefaultAsync(s => s.TenantId == "22222222-2222-2222-2222-222222222222");
            if (pastDueSub == null)
            {
                db.PlanSubscriptions.Add(new Domain.Plans.PlanSubscription
                {
                    ID = Guid.Parse("a2222222-2222-2222-2222-222222222222"),
                    TenantId = "22222222-2222-2222-2222-222222222222",
                    PlanType = Domain.Plans.Enums.PlanType.Standard,
                    Status = Domain.Plans.Enums.SubscriptionStatus.PastDue,
                    QuotaDocuments = 5,
                    MaxUsers = 0,
                    ExternalPaymentId = "pay_std_pastdue_002",
                    StartDate = DateTime.UtcNow.AddDays(-40),
                    EndDate = DateTime.UtcNow.AddDays(-10),
                    CreatedAt = DateTime.UtcNow.AddDays(-40)
                });
            }

            // 3. User Standard Suspenso (Suspended)
            const string suspendedEmail = "standard.suspended@singularsystem.com.br";
            var suspendedUser = await userManager.FindByEmailAsync(suspendedEmail);
            if (suspendedUser == null)
            {
                suspendedUser = new ApplicationUser
                {
                    Id = "33333333-3333-3333-3333-333333333333",
                    UserName = suspendedEmail,
                    Email = suspendedEmail,
                    EmailConfirmed = true,
                    FullName = "Prof. Carlos Standard (Suspenso - Suspended)",
                    DateOfBirth = DateTime.Parse("1979-02-28"),
                    Sex = Sex.Male,
                    Address = "Rua Ipiranga, 200",
                    City = "São Paulo",
                    State = "SP",
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true
                };
                var res = await userManager.CreateAsync(suspendedUser, password);
                if (res.Succeeded)
                {
                    await userManager.AddToRolesAsync(suspendedUser, new[] { "Teacher", "AutonomousProfessional" });
                }
            }

            var suspendedSub = await db.PlanSubscriptions.FirstOrDefaultAsync(s => s.TenantId == "33333333-3333-3333-3333-333333333333");
            if (suspendedSub == null)
            {
                db.PlanSubscriptions.Add(new Domain.Plans.PlanSubscription
                {
                    ID = Guid.Parse("a3333333-3333-3333-3333-333333333333"),
                    TenantId = "33333333-3333-3333-3333-333333333333",
                    PlanType = Domain.Plans.Enums.PlanType.Standard,
                    Status = Domain.Plans.Enums.SubscriptionStatus.Suspended,
                    QuotaDocuments = 5,
                    MaxUsers = 0,
                    ExternalPaymentId = "pay_std_suspended_003",
                    StartDate = DateTime.UtcNow.AddDays(-60),
                    EndDate = DateTime.UtcNow.AddDays(-30),
                    CreatedAt = DateTime.UtcNow.AddDays(-60)
                });
            }

            // 4. User Golden Ativo
            const string goldenEmail = "golden@singularsystem.com.br";
            var goldenUser = await userManager.FindByEmailAsync(goldenEmail);
            if (goldenUser == null)
            {
                goldenUser = new ApplicationUser
                {
                    Id = "44444444-4444-4444-4444-444444444444",
                    UserName = goldenEmail,
                    Email = goldenEmail,
                    EmailConfirmed = true,
                    FullName = "Profa. Juliana Golden (Ilimitado)",
                    DateOfBirth = DateTime.Parse("1990-10-15"),
                    Sex = Sex.Female,
                    Address = "Av. Brasil, 500",
                    City = "Campinas",
                    State = "SP",
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true
                };
                var res = await userManager.CreateAsync(goldenUser, password);
                if (res.Succeeded)
                {
                    await userManager.AddToRolesAsync(goldenUser, new[] { "Teacher", "AutonomousProfessional" });
                }
            }

            var goldenSub = await db.PlanSubscriptions.FirstOrDefaultAsync(s => s.TenantId == "44444444-4444-4444-4444-444444444444");
            if (goldenSub == null)
            {
                db.PlanSubscriptions.Add(new Domain.Plans.PlanSubscription
                {
                    ID = Guid.Parse("a4444444-4444-4444-4444-444444444444"),
                    TenantId = "44444444-4444-4444-4444-444444444444",
                    PlanType = Domain.Plans.Enums.PlanType.Golden,
                    Status = Domain.Plans.Enums.SubscriptionStatus.Active,
                    QuotaDocuments = 0,
                    MaxUsers = 0,
                    ExternalPaymentId = "pay_gld_active_004",
                    StartDate = DateTime.UtcNow,
                    EndDate = DateTime.UtcNow.AddDays(30),
                    CreatedAt = DateTime.UtcNow
                });
            }

            // 5. User Empresa (SchoolAdmin)
            const string empresaAdminEmail = "empresa.admin@singularsystem.com.br";
            var empresaAdminUser = await userManager.FindByEmailAsync(empresaAdminEmail);
            if (empresaAdminUser == null)
            {
                empresaAdminUser = new ApplicationUser
                {
                    Id = "55555555-5555-5555-5555-555555555555",
                    UserName = empresaAdminEmail,
                    Email = empresaAdminEmail,
                    EmailConfirmed = true,
                    FullName = "Diretoria Colégio Vanguarda (SchoolAdmin)",
                    DateOfBirth = DateTime.Parse("1975-04-20"),
                    Sex = Sex.Other,
                    Address = "Rua das Palmeiras, 1000",
                    City = "São Paulo",
                    State = "SP",
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true
                };
                var res = await userManager.CreateAsync(empresaAdminUser, password);
                if (res.Succeeded)
                {
                    await userManager.AddToRoleAsync(empresaAdminUser, "SchoolAdmin");
                }
            }

            var empresaSub = await db.PlanSubscriptions.FirstOrDefaultAsync(s => s.TenantId == "55555555-5555-5555-5555-555555555555");
            if (empresaSub == null)
            {
                db.PlanSubscriptions.Add(new Domain.Plans.PlanSubscription
                {
                    ID = Guid.Parse("a5555555-5555-5555-5555-555555555555"),
                    TenantId = "55555555-5555-5555-5555-555555555555",
                    PlanType = Domain.Plans.Enums.PlanType.Empresa,
                    Status = Domain.Plans.Enums.SubscriptionStatus.Active,
                    QuotaDocuments = 0,
                    MaxUsers = 3,
                    ExternalPaymentId = "pay_emp_active_005",
                    StartDate = DateTime.UtcNow,
                    EndDate = DateTime.UtcNow.AddDays(30),
                    CreatedAt = DateTime.UtcNow
                });
            }

            var profConfig = await db.TenantProfessionalConfigs.FirstOrDefaultAsync(c => c.TenantId == "55555555-5555-5555-5555-555555555555");
            if (profConfig == null)
            {
                db.TenantProfessionalConfigs.Add(new TenantProfessionalConfig
                {
                    Id = Guid.Parse("c5555555-5555-5555-5555-555555555555"),
                    TenantId = "55555555-5555-5555-5555-555555555555",
                    PsychologistEnabled = true,
                    PsychopedagogueEnabled = true,
                    SocialWorkEnabled = false,
                    UpdatedAt = DateTime.UtcNow,
                    UpdatedBy = "55555555-5555-5555-5555-555555555555"
                });
            }

            // Subordinado 1: Professor
            const string empresaProfEmail = "empresa.professor@singularsystem.com.br";
            var empresaProfUser = await userManager.FindByEmailAsync(empresaProfEmail);
            if (empresaProfUser == null)
            {
                empresaProfUser = new ApplicationUser
                {
                    Id = "66666666-6666-6666-6666-666666666666",
                    UserName = empresaProfEmail,
                    Email = empresaProfEmail,
                    EmailConfirmed = true,
                    FullName = "Prof. Rodrigo (Colégio Vanguarda)",
                    DateOfBirth = DateTime.Parse("1988-06-11"),
                    Sex = Sex.Male,
                    Address = "Rua das Palmeiras, 1000",
                    City = "São Paulo",
                    State = "SP",
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true,
                    TenantId = "55555555-5555-5555-5555-555555555555"
                };
                var res = await userManager.CreateAsync(empresaProfUser, password);
                if (res.Succeeded)
                {
                    await userManager.AddToRoleAsync(empresaProfUser, "Teacher");
                }
            }

            // Subordinado 2: Psicóloga
            const string empresaPsicoEmail = "empresa.psicologo@singularsystem.com.br";
            var empresaPsicoUser = await userManager.FindByEmailAsync(empresaPsicoEmail);
            if (empresaPsicoUser == null)
            {
                empresaPsicoUser = new ApplicationUser
                {
                    Id = "77777777-7777-7777-7777-777777777777",
                    UserName = empresaPsicoEmail,
                    Email = empresaPsicoEmail,
                    EmailConfirmed = true,
                    FullName = "Dra. Patricia Psicóloga (Colégio Vanguarda)",
                    DateOfBirth = DateTime.Parse("1992-09-30"),
                    Sex = Sex.Female,
                    Address = "Rua das Palmeiras, 1000",
                    City = "São Paulo",
                    State = "SP",
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true,
                    TenantId = "55555555-5555-5555-5555-555555555555"
                };
                var res = await userManager.CreateAsync(empresaPsicoUser, password);
                if (res.Succeeded)
                {
                    await userManager.AddToRoleAsync(empresaPsicoUser, "Psychologist");
                }
            }

            // Alunos Escola
            if (!await db.Students.AnyAsync(s => s.TenantId == "55555555-5555-5555-5555-555555555555"))
            {
                db.Students.AddRange(
                    new Student
                    {
                        ID = Guid.Parse("55555555-aaaa-1111-1111-111111111111"),
                        FullName = "Lucas Gabriel Escola",
                        Sex = Sex.Male,
                        DateOfBirth = DateTime.Parse("2015-02-14"),
                        Address = "Rua Escolar, 10",
                        State = "SP",
                        City = "São Paulo",
                        Serie = Serie.ThirdYear,
                        NameOfPersonResponsible = "Renata Gabriel",
                        TenantId = "55555555-5555-5555-5555-555555555555",
                        CreatedAt = DateTime.UtcNow,
                        IsActive = true
                    },
                    new Student
                    {
                        ID = Guid.Parse("55555555-aaaa-1111-1111-222222222222"),
                        FullName = "Beatriz Silva Escola",
                        Sex = Sex.Female,
                        DateOfBirth = DateTime.Parse("2016-08-19"),
                        Address = "Rua Escolar, 20",
                        State = "SP",
                        City = "São Paulo",
                        Serie = Serie.SecondYear,
                        NameOfPersonResponsible = "Marcio Silva",
                        TenantId = "55555555-5555-5555-5555-555555555555",
                        CreatedAt = DateTime.UtcNow,
                        IsActive = true
                    }
                );
            }

            // 6. User Público / Legado
            const string publicoEmail = "publico.professor@singularsystem.com.br";
            var publicoUser = await userManager.FindByEmailAsync(publicoEmail);
            if (publicoUser == null)
            {
                publicoUser = new ApplicationUser
                {
                    Id = "88888888-8888-8888-8888-888888888888",
                    UserName = publicoEmail,
                    Email = publicoEmail,
                    EmailConfirmed = true,
                    FullName = "Prof. Roberto (Rede Pública Municipal)",
                    DateOfBirth = DateTime.Parse("1983-12-01"),
                    Sex = Sex.Male,
                    Address = "Rua do Porto, 300",
                    City = "Santos",
                    State = "SP",
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true
                };
                var res = await userManager.CreateAsync(publicoUser, password);
                if (res.Succeeded)
                {
                    await userManager.AddToRoleAsync(publicoUser, "Teacher");
                }
            }

            // 7. User Standard-B (Vizinha para teste de isolamento multi-tenant)
            const string vizinhoEmail = "standard.vizinho@singularsystem.com.br";
            var vizinhoUser = await userManager.FindByEmailAsync(vizinhoEmail);
            if (vizinhoUser == null)
            {
                vizinhoUser = new ApplicationUser
                {
                    Id = "99999999-9999-9999-9999-999999999999",
                    UserName = vizinhoEmail,
                    Email = vizinhoEmail,
                    EmailConfirmed = true,
                    FullName = "Profa. Amanda Standard (Vizinha SP)",
                    DateOfBirth = DateTime.Parse("1987-03-25"),
                    Sex = Sex.Female,
                    Address = "Rua Augusta, 800",
                    City = "São Paulo",
                    State = "SP",
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true
                };
                var res = await userManager.CreateAsync(vizinhoUser, password);
                if (res.Succeeded)
                {
                    await userManager.AddToRolesAsync(vizinhoUser, new[] { "Teacher", "AutonomousProfessional" });
                }
            }

            var vizinhoSub = await db.PlanSubscriptions.FirstOrDefaultAsync(s => s.TenantId == "99999999-9999-9999-9999-999999999999");
            if (vizinhoSub == null)
            {
                db.PlanSubscriptions.Add(new Domain.Plans.PlanSubscription
                {
                    ID = Guid.Parse("a9999999-9999-9999-9999-999999999999"),
                    TenantId = "99999999-9999-9999-9999-999999999999",
                    PlanType = Domain.Plans.Enums.PlanType.Standard,
                    Status = Domain.Plans.Enums.SubscriptionStatus.Active,
                    QuotaDocuments = 5,
                    MaxUsers = 0,
                    ExternalPaymentId = "pay_std_vizinho_007",
                    StartDate = DateTime.UtcNow,
                    EndDate = DateTime.UtcNow.AddDays(30),
                    CreatedAt = DateTime.UtcNow
                });
            }

            if (!await db.Students.AnyAsync(s => s.TenantId == "99999999-9999-9999-9999-999999999999"))
            {
                db.Students.AddRange(
                    new Student
                    {
                        ID = Guid.Parse("99999999-aaaa-1111-1111-111111111111"),
                        FullName = "Arthur Miguel Vizinho",
                        Sex = Sex.Male,
                        DateOfBirth = DateTime.Parse("2016-04-12"),
                        Address = "Rua Augusta, 810",
                        State = "SP",
                        City = "São Paulo",
                        Serie = Serie.SecondYear,
                        NameOfPersonResponsible = "Sandra Miguel",
                        TenantId = "99999999-9999-9999-9999-999999999999",
                        CreatedAt = DateTime.UtcNow,
                        IsActive = true
                    },
                    new Student
                    {
                        ID = Guid.Parse("99999999-aaaa-1111-1111-222222222222"),
                        FullName = "Alice Ferreira Vizinha",
                        Sex = Sex.Female,
                        DateOfBirth = DateTime.Parse("2015-10-30"),
                        Address = "Rua Augusta, 820",
                        State = "SP",
                        City = "São Paulo",
                        Serie = Serie.ThirdYear,
                        NameOfPersonResponsible = "Paulo Ferreira",
                        TenantId = "99999999-9999-9999-9999-999999999999",
                        CreatedAt = DateTime.UtcNow,
                        IsActive = true
                    }
                );
            }

            await db.SaveChangesAsync();
        }

        public static Task SeedAsync(AppDbContext db)
        {
            // Req 2.7: termo AEE_TERMO_RESPONSABILIDADE removido (ADR-007).
            return Task.CompletedTask;
        }

        internal static bool ShouldSeedDevelopmentFixtures(IHostEnvironment environment)
            => environment.IsDevelopment();

        public static async Task<WebApplication> SeedIdentityData(this WebApplication app)
        {
            using (var scope = app.Services.CreateScope())
            {
                var serviceProvider = scope.ServiceProvider;

                var roleManager = serviceProvider.GetRequiredService<RoleManager<IdentityRole>>();
                var userManager = serviceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                await SeedRolesAsync(roleManager);
                await SeedAdminUserAsync(userManager, roleManager);
                if (ShouldSeedDevelopmentFixtures(app.Environment))
                {
                    await SeedModule3TestDataAsync(userManager, roleManager, db);
                }
                await SeedAsync(db);
            }

            return app;
        }
    }
}
