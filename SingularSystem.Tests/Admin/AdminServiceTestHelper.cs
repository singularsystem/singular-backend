using System;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Configuration;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Plans;
using SingularSystem.Infrastructure.Plans;
using SingularSystem.Interfaces;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.Admin
{
    internal sealed class AdminServiceTestFixture : IDisposable
    {
        private readonly SqliteConnection _conn;
        public ServiceProvider ServiceProvider { get; }
        public IServiceScope Scope { get; }
        public AppDbContext Db { get; }
        public UserManager<ApplicationUser> UserManager { get; }
        public RoleManager<IdentityRole> RoleManager { get; }
        public PlatformTenantReader Reader { get; }
        public AdminAuditService AuditService { get; }
        public AdminSubscriptionService Service { get; }
        public FakeEmailService? EmailService { get; }

        public AdminServiceTestFixture(bool withFailingEmail = false, bool withEmailService = true)
        {
            _conn = new SqliteConnection("DataSource=:memory:");
            _conn.Open();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDataProtection();
            services.AddDbContext<AppDbContext>(opt => opt.UseSqlite(_conn));
            services.AddIdentityCore<ApplicationUser>(opt =>
            {
                opt.User.RequireUniqueEmail = true;
                opt.Password.RequireUppercase = false;
                opt.Password.RequireLowercase = true;
                opt.Password.RequireDigit = true;
                opt.Password.RequireNonAlphanumeric = true;
                opt.Password.RequiredLength = 6;
            })
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();

            ServiceProvider = services.BuildServiceProvider();
            Scope = ServiceProvider.CreateScope();

            Db = Scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Db.Database.EnsureCreated();

            UserManager = Scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            RoleManager = Scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

            var profSvc = new TenantProfessionalConfigService(new TenantProfessionalConfigRepository(Db));
            AuditService = new AdminAuditService(Db);
            Reader = new PlatformTenantReader(Db, profSvc, AuditService);
            if (withEmailService)
            {
                EmailService = new FakeEmailService { AlwaysFail = withFailingEmail };
            }

            var checkoutEmail = new CheckoutEmailService(new CheckoutOptions
            {
                FrontendUrl = "https://app.singularsystem.com.br"
            });

            Service = new AdminSubscriptionService(
                Db,
                UserManager,
                RoleManager,
                new RoleProvisioningRule(),
                new SubscriptionTransitionCore(),
                AuditService,
                Reader,
                new CapturingLogger<AdminSubscriptionService>(),
                checkoutEmail,
                EmailService);
        }

        public ApplicationUser CreateUser(string id, string email, string fullName, string? tenantId, bool isActive = true)
        {
            var user = new ApplicationUser
            {
                Id = id,
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                FullName = fullName,
                TenantId = tenantId,
                IsActive = isActive,
                CreatedAt = DateTime.UtcNow.AddDays(-5),
                Address = string.Empty,
                City = string.Empty,
                State = string.Empty
            };
            var res = UserManager.CreateAsync(user, "Teste@123").GetAwaiter().GetResult();
            if (!res.Succeeded)
            {
                throw new InvalidOperationException(string.Join(", ", res.Errors));
            }
            return user;
        }

        public void EnsureRoleAndAssign(ApplicationUser user, string roleName)
        {
            if (!RoleManager.RoleExistsAsync(roleName).GetAwaiter().GetResult())
            {
                RoleManager.CreateAsync(new IdentityRole(roleName)).GetAwaiter().GetResult();
            }
            UserManager.AddToRoleAsync(user, roleName).GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            Scope.Dispose();
            ServiceProvider.Dispose();
            _conn.Dispose();
        }
    }
}
