using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Authorization;
using SingularSystem.Configuration;
using SingularSystem.Controllers;
using SingularSystem.Domain.Access;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Domain.Tenancy;
using SingularSystem.DTOs.Users;
using SingularSystem.Extensions;
using SingularSystem.Filters;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Services;
using SingularSystem.Tests.Admin;
using SingularSystem.Tests.TestHelpers;
using Xunit;

namespace SingularSystem.Tests.Security
{
    public sealed class Stage2UserHierarchyAndSessionTests
    {
        private const string TestJwtSecret = "TEST_ONLY_STAGE2_JWT_SECRET_32_BYTES_MIN!";
        private const string TestIssuer = "SingularSystem_Test";
        private const string TestAudience = "SingularSystem_Test";

        private sealed class FakeTenantContext : ITenantContext
        {
            public string? TenantId { get; init; }
            public bool IsPrivatePlan { get; init; }
            public PlanSubscription? Subscription { get; init; }
        }

        private sealed class DummyPlanService : IPlanService
        {
            public Task<PlanSubscription?> GetActiveSubscriptionAsync(string tenantId) => Task.FromResult<PlanSubscription?>(null);
            public Task<PlanSubscription?> GetCurrentSubscriptionAsync(string tenantId) => Task.FromResult<PlanSubscription?>(null);
            public Task<QuotaResult> CheckStudentQuotaAsync(string tenantId) => Task.FromResult(new QuotaResult(true, 0, 0));
            public Task<QuotaResult> CheckStudentQuotaAsync(string tenantId, int additional) => Task.FromResult(new QuotaResult(true, 0, 0));
        }

        private sealed class DummyTenantUserService : ITenantUserService
        {
            public Task<int> CountActiveAsync(string tenantId) => Task.FromResult(0);
            public Task<SchoolUsersResult> ListAsync(string tenantId, int page, int pageSize, string? searchTerm = null) =>
                throw new NotSupportedException();
            public Task<DeactivateUserResult> DeactivateAsync(string callerId, string tenantId, string targetId) =>
                throw new NotSupportedException();
        }

        private sealed class DummyProfessionalConfigService : ITenantProfessionalConfigService
        {
            public Task<ProfessionalConfigDto> GetEffectiveAsync(string tenantId) => throw new NotSupportedException();
            public Task<ProfessionalConfigUpdateResult> UpdateBySchoolAdminAsync(string tenantId, string callerId, bool psychologistEnabled, bool psychopedagogueEnabled, bool? socialWorkEnabled) =>
                throw new NotSupportedException();
            public Task<ProfessionalConfigDto> UpdateByAdminAsync(string tenantId, string callerId, bool psychologistEnabled, bool psychopedagogueEnabled, bool socialWorkEnabled) =>
                throw new NotSupportedException();
            public Task<bool> IsTypeEnabledAsync(string tenantId, string type) => Task.FromResult(true);
        }

        private static (UsersController Controller, AppDbContext Db, UserManager<ApplicationUser> UserManager, RoleManager<IdentityRole> RoleManager, DefaultHttpContext HttpContext, IServiceProvider Sp) CreateUsersHarness(ITenantContext? tenantContext = null)
        {
            var dbName = $"stage2-{Guid.NewGuid():N}";
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["JWTSecret"] = TestJwtSecret,
                    ["JwtIssuer"] = TestIssuer,
                    ["JwtAudience"] = TestAudience
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHttpContextAccessor();
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
            services.AddIdentityHandlersAndStores()
                    .ConfigureIdentityOptions()
                    .AddIdentityAuth(config);
            services.AddSecurityHardeningServices();
            services.AddSingleton<IConfiguration>(config);

            var sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<AppDbContext>();
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
            var signInManager = sp.GetRequiredService<SignInManager<ApplicationUser>>();
            var authService = sp.GetRequiredService<IAuthorizationService>();
            var httpContextAccessor = sp.GetRequiredService<IHttpContextAccessor>();

            var httpContext = new DefaultHttpContext { RequestServices = sp };
            httpContextAccessor.HttpContext = httpContext;

            var notificationService = new NotificationService(
                db,
                NullLogger<NotificationService>.Instance,
                new FakeHubContext(),
                userManager);

            var controller = new UsersController(
                userManager,
                roleManager,
                signInManager,
                NullLogger<UsersController>.Instance,
                db,
                notificationService,
                config,
                authService,
                new DummyPlanService(),
                tenantContext ?? new FakeTenantContext(),
                new DummyTenantUserService(),
                new DummyProfessionalConfigService(),
                sp.GetRequiredService<IUserManagementPolicy>())
            {
                ControllerContext = new ControllerContext { HttpContext = httpContext }
            };

            return (controller, db, userManager, roleManager, httpContext, sp);
        }

        private static async Task<ApplicationUser> SeedUserAsync(
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole> roleManager,
            string email,
            string role,
            string state = "PI",
            string city = "Piripiri",
            string? tenantId = null,
            string? password = null,
            bool mustChangePassword = false)
        {
            if (!await roleManager.RoleExistsAsync(role))
            {
                await roleManager.CreateAsync(new IdentityRole(role));
            }

            var user = new ApplicationUser
            {
                Id = Guid.NewGuid().ToString(),
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                FullName = "Teste Stage2",
                DateOfBirth = new DateTime(1990, 1, 1),
                Address = "Rua A",
                State = state,
                City = city,
                TenantId = tenantId,
                MustChangePassword = mustChangePassword,
                IsActive = true
            };

            var res = password != null
                ? await userManager.CreateAsync(user, password)
                : await userManager.CreateAsync(user);
            Assert.True(res.Succeeded, string.Join("; ", res.Errors.Select(e => e.Description)));
            await userManager.AddToRoleAsync(user, role);
            return user;
        }

        private static void SetUser(DefaultHttpContext httpContext, ApplicationUser user, params string[] roles)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user.Id) };
            claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
        }

        [Fact]
        public void UserManagementPolicy_BlocksMunicipalManagerFromPrivilegedCrossCityAndPrivateTargets()
        {
            var policy = new UserManagementPolicy();
            var manager = new ApplicationUser { Id = "mgr-1", State = "PI", City = "Piripiri" };
            var mgrRoles = new List<string> { "MunicipalManager" };

            Assert.False(policy.CanAssignRole(mgrRoles, "Admin"));
            Assert.False(policy.CanAssignRole(mgrRoles, "SchoolAdmin"));
            Assert.False(policy.CanAssignRole(mgrRoles, "AutonomousProfessional"));
            Assert.True(policy.CanAssignRole(mgrRoles, "Teacher"));
            Assert.True(policy.CanAssignRole(mgrRoles, "Secretary"));

            var sameCityTeacher = new ApplicationUser { Id = "t-1", State = "Piauí", City = "piripiri" };
            var otherCityTeacher = new ApplicationUser { Id = "t-2", State = "PI", City = "Teresina" };
            var privateUser = new ApplicationUser { Id = "p-1", State = "PI", City = "Piripiri", TenantId = "tenant-a" };
            var adminTarget = new ApplicationUser { Id = "a-1", State = "PI", City = "Piripiri" };

            Assert.True(policy.CanManageUser(manager, mgrRoles, sameCityTeacher, new[] { "Teacher" }, targetHasPrivateSubscription: false));
            Assert.False(policy.CanManageUser(manager, mgrRoles, otherCityTeacher, new[] { "Teacher" }, targetHasPrivateSubscription: false));
            Assert.False(policy.CanManageUser(manager, mgrRoles, privateUser, new[] { "Teacher" }, targetHasPrivateSubscription: false));
            Assert.False(policy.CanManageUser(manager, mgrRoles, sameCityTeacher, new[] { "Teacher" }, targetHasPrivateSubscription: true));
            Assert.False(policy.CanManageUser(manager, mgrRoles, adminTarget, new[] { "Admin" }, targetHasPrivateSubscription: false));
        }

        [Fact]
        public async Task UsersController_MunicipalManager_CannotRegisterAdminOrResetOtherCityOrPrivateUser()
        {
            var (controller, _, userManager, roleManager, httpContext, _) = CreateUsersHarness();
            var manager = await SeedUserAsync(userManager, roleManager, "mgr@piripiri.gov.br", "MunicipalManager", "PI", "Piripiri");
            var otherCity = await SeedUserAsync(userManager, roleManager, "t@teresina.gov.br", "Teacher", "PI", "Teresina");
            var privateUser = await SeedUserAsync(userManager, roleManager, "priv@escola.com", "SchoolAdmin", "PI", "Piripiri", tenantId: "tenant-x");

            SetUser(httpContext, manager, "MunicipalManager");

            var regAdmin = await controller.Register(new UserRequest
            {
                FullName = "Evil Admin",
                Email = "evil@test.com",
                Type = "Admin",
                State = "PI",
                City = "Piripiri",
                Sex = "Masculino",
                DateOfBirth = new DateTime(1990, 1, 1)
            });
            var regObj = Assert.IsType<ObjectResult>(regAdmin);
            Assert.Equal(StatusCodes.Status403Forbidden, regObj.StatusCode);

            var resetOtherCity = await controller.ResetPassword(new ResetPassword
            {
                ID = otherCity.Id,
                NewPassword = "Strong#Password1",
                ConfirmNewPassword = "Strong#Password1"
            });
            Assert.IsType<ForbidResult>(resetOtherCity);

            var resetPrivate = await controller.ResetPassword(new ResetPassword
            {
                ID = privateUser.Id,
                NewPassword = "Strong#Password1",
                ConfirmNewPassword = "Strong#Password1"
            });
            Assert.IsType<ForbidResult>(resetPrivate);

            var bulkRes = await controller.BulkResetPassword(new List<string> { otherCity.Email!, privateUser.Email! });
            var bulkOk = Assert.IsType<OkObjectResult>(bulkRes);
            var json = System.Text.Json.JsonSerializer.Serialize(bulkOk.Value);
            Assert.Contains("0 sucesso(s), 2 falha(s)", json);
        }

        [Fact]
        public async Task UsersController_Login_LockedOutReturnsSameMessageAsInvalidPassword()
        {
            var (controller, _, userManager, roleManager, _, _) = CreateUsersHarness();
            var user = await SeedUserAsync(userManager, roleManager, "lock@test.com", "Teacher", password: "Valid#Password1");
            await userManager.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddMinutes(15));

            var lockedRes = await controller.Login(new LoginRequest { Email = "lock@test.com", Password = "Valid#Password1" });
            var wrongRes = await controller.Login(new LoginRequest { Email = "lock@test.com", Password = "Wrong#Password1" });

            var lockedMsg = Assert.IsType<ApiResponse<object>>(Assert.IsType<BadRequestObjectResult>(lockedRes).Value).Message;
            var wrongMsg = Assert.IsType<ApiResponse<object>>(Assert.IsType<BadRequestObjectResult>(wrongRes).Value).Message;

            Assert.Equal("Usuário ou senha incorretos", lockedMsg);
            Assert.Equal(wrongMsg, lockedMsg);
        }

        [Fact]
        public async Task UsersController_EmailChange_Reactivate_And_TenantDeactivate_RotateSecurityStamp()
        {
            var (controller, db, userManager, roleManager, httpContext, _) = CreateUsersHarness();
            var admin = await SeedUserAsync(userManager, roleManager, "admin2@test.com", "Admin");
            var target = await SeedUserAsync(userManager, roleManager, "target2@test.com", "Teacher", tenantId: null);
            var stampBeforeEmail = target.SecurityStamp;

            SetUser(httpContext, admin, "Admin");
            var updateRes = await controller.UpdateUser(new UserUpdateRequest
            {
                ID = target.Id,
                FullName = target.FullName,
                Email = "target2-new@test.com",
                PhoneNumber = "86999990000",
                Sex = "Feminino",
                DateOfBirth = new DateTime(1990, 1, 1),
                Address = "Rua A",
                State = "PI",
                City = "Piripiri"
            });
            Assert.IsType<OkObjectResult>(updateRes);
            var afterEmail = await userManager.FindByIdAsync(target.Id);
            Assert.NotEqual(stampBeforeEmail, afterEmail!.SecurityStamp);

            var stampBeforeReactivate = afterEmail.SecurityStamp;
            afterEmail.IsActive = false;
            await userManager.UpdateAsync(afterEmail);
            var reactRes = await controller.ReactivateUser(Guid.Parse(target.Id));
            Assert.IsType<OkObjectResult>(reactRes);
            var afterReact = await userManager.FindByIdAsync(target.Id);
            Assert.NotEqual(stampBeforeReactivate, afterReact!.SecurityStamp);

            // TenantUserService.DeactivateAsync
            var schoolUser = await SeedUserAsync(userManager, roleManager, "sub@escola.com", "Teacher", tenantId: "tenant-s");
            var stampBeforeDeact = schoolUser.SecurityStamp;
            var tenantUserSvc = new TenantUserService(userManager, new DummyPlanService());
            var deactRes = await tenantUserSvc.DeactivateAsync("owner-s", "tenant-s", schoolUser.Id);
            Assert.Equal(DeactivateUserResult.Deactivated, deactRes);
            var afterDeact = await userManager.FindByIdAsync(schoolUser.Id);
            Assert.NotEqual(stampBeforeDeact, afterDeact!.SecurityStamp);
        }

        [Fact]
        public async Task MustChangePasswordActionFilter_BlocksProtectedRoutesAndAllowsResetLogoutMe()
        {
            var (_, _, userManager, roleManager, _, _) = CreateUsersHarness();
            var user = await SeedUserAsync(userManager, roleManager, "first@test.com", "Teacher", mustChangePassword: true);
            var filter = new MustChangePasswordActionFilter(userManager);

            async Task<ActionExecutedContext> RunAsync(string routeTemplate)
            {
                var http = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, user.Id)
                    }, "Bearer"))
                };
                var actionDesc = new ActionDescriptor
                {
                    AttributeRouteInfo = new AttributeRouteInfo { Template = routeTemplate }
                };
                var executing = new ActionExecutingContext(
                    new ActionContext(http, new RouteData(), actionDesc),
                    new List<IFilterMetadata>(),
                    new Dictionary<string, object?>(),
                    new object());

                var executed = new ActionExecutedContext(
                    new ActionContext(http, new RouteData(), actionDesc),
                    new List<IFilterMetadata>(),
                    new object());

                await filter.OnActionExecutionAsync(executing, () => Task.FromResult(executed));
                if (executing.Result != null)
                {
                    executed.Result = executing.Result;
                }
                return executed;
            }

            var blocked = await RunAsync("api/v1/students");
            var obj = Assert.IsType<ObjectResult>(blocked.Result);
            Assert.Equal(StatusCodes.Status403Forbidden, obj.StatusCode);
            Assert.Equal("MUST_CHANGE_PASSWORD", Assert.IsType<ApiResponse<object>>(obj.Value).ErrorCode);

            Assert.Null((await RunAsync("api/v1/users/reset-password")).Result);
            Assert.Null((await RunAsync("api/v1/users/logout")).Result);
            Assert.Null((await RunAsync("api/v1/users/me")).Result);
        }

        [Fact]
        public void SchoolsController_And_StudentsController_HaveExpectedAuthorizationAttributes()
        {
            Assert.NotNull(typeof(SchoolsController).GetCustomAttribute<AuthorizeAttribute>(inherit: true));
            Assert.Null(typeof(SchoolsController).GetMethod("GetAllSchoolsByCity")!.GetCustomAttribute<AllowAnonymousAttribute>());
            Assert.Equal("AdminOrSecretary", typeof(SchoolsController).GetMethod("CreateSchool")!.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
            Assert.NotNull(typeof(SchoolsController).GetMethod("UpdateSchool")!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
            Assert.NotNull(typeof(SchoolsController).GetMethod("DeactivateSchool")!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);

            Assert.NotNull(typeof(StudentsController).GetMethod("CreateStudent")!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
            Assert.NotNull(typeof(StudentsController).GetMethod("UpdateStudent")!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
            Assert.NotNull(typeof(StudentsController).GetMethod("DeactivateStudent")!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
        }

        [Fact]
        public void StudentDocumentIndexes_AreScopedByTenantInEfModel()
        {
            using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"idx-{Guid.NewGuid():N}")
                .Options);

            var studentEntity = db.Model.FindEntityType(typeof(Student))!;
            var indexNames = studentEntity.GetIndexes().Select(i => i.GetDatabaseName()).ToHashSet();

            Assert.Contains("IX_Students_TenantId_CPF_Private", indexNames);
            Assert.Contains("IX_Students_CPF_Public", indexNames);
            Assert.Contains("IX_Students_TenantId_SUSCard_Private", indexNames);
            Assert.Contains("IX_Students_SUSCard_Public", indexNames);
            Assert.Contains("IX_Students_TenantId_RG_Private", indexNames);
            Assert.Contains("IX_Students_RG_Public", indexNames);
        }

        [Fact]
        public void ResetPasswordDto_ValidatesConfirmNewPasswordMatchesNewPassword()
        {
            var dto = new ResetPassword
            {
                ID = "u1",
                NewPassword = "Strong#Password1",
                ConfirmNewPassword = "Different#Password2"
            };
            var results = new List<ValidationResult>();
            var isValid = Validator.TryValidateObject(dto, new ValidationContext(dto), results, validateAllProperties: true);
            Assert.False(isValid);
            Assert.Contains(results, r => r.MemberNames.Contains(nameof(ResetPassword.ConfirmNewPassword)));
        }

        [Fact]
        public async Task AdminSubscriptionService_CreateAsync_RejectsAdminAndPublicUsersWithoutCancelledSubscription()
        {
            using var fx = new AdminServiceTestFixture();
            var admin = fx.CreateUser("admin-1", "admin@singular.com", "Admin", null);
            await fx.RoleManager.CreateAsync(new IdentityRole("Admin"));
            await fx.UserManager.AddToRoleAsync(admin, "Admin");

            var publicUser = fx.CreateUser("pub-1", "prof@prefeitura.gov.br", "Prof Público", null);
            await fx.RoleManager.CreateAsync(new IdentityRole("Teacher"));
            await fx.UserManager.AddToRoleAsync(publicUser, "Teacher");

            var adminEx = await Assert.ThrowsAsync<AdminOperationException>(() =>
                fx.Service.CreateAsync(
                    new CreateTenantRequest("admin@singular.com", "Admin", PlanType.Standard, DateTime.UtcNow, null, null, null, "Tentativa de conversao de admin"),
                    "actor-1",
                    "corr-1"));
            Assert.Equal(StatusCodes.Status409Conflict, adminEx.StatusCode);
            Assert.Equal("ADMIN_ACCOUNT_FORBIDDEN", adminEx.ErrorCode);

            var pubEx = await Assert.ThrowsAsync<AdminOperationException>(() =>
                fx.Service.CreateAsync(
                    new CreateTenantRequest("prof@prefeitura.gov.br", "Prof", PlanType.Standard, DateTime.UtcNow, null, null, null, "Tentativa de conversao de conta publica"),
                    "actor-1",
                    "corr-2"));
            Assert.Equal(StatusCodes.Status409Conflict, pubEx.StatusCode);
            Assert.Equal("PUBLIC_USER_CONVERSION_FORBIDDEN", pubEx.ErrorCode);
        }

        [Fact]
        public void ConfigValidator_RejectsShortJwtSecretOrMissingIssuerOrAudience()
        {
            var baseDict = new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=localhost;Database=db;",
                ["JWTSecret"] = "short_secret",
                ["JwtIssuer"] = "",
                ["JwtAudience"] = "",
                ["S3BucketAccessKey"] = "k",
                ["S3BucketSecretKey"] = "s",
                ["S3BucketName"] = "b",
                ["S3SignedDocumentsBucketName"] = "sb",
                ["NeckSign:BaseUrl"] = "https://api.necksign.com",
                ["NeckSign:ApiKey"] = "k",
                ["NeckSign:WebhookSecret"] = "w",
                ["NeckSign:WebhookUrl"] = "https://app.singular.com/wh",
                ["Smtp:Host"] = "smtp.test.com",
                ["Smtp:Port"] = "587",
                ["Smtp:Username"] = "u",
                ["Smtp:Password"] = "p",
                ["Smtp:FromAddress"] = "a@test.com",
                ["IntegrationSettings:ApiKey"] = "k",
                ["PublicValidation:BaseUrl"] = "https://app.singular.com",
                ["Checkout:Kiwify:WebhookToken"] = "kiwify",
                ["Checkout:Greenn:WebhookToken"] = "greenn"
            };

            var result = ConfigValidator.Validate(new ConfigurationBuilder().AddInMemoryCollection(baseDict).Build());
            Assert.False(result.IsValid);
            Assert.Contains("JWTSecret", result.MissingOrInvalidKeys);
            Assert.Contains("JwtIssuer", result.MissingOrInvalidKeys);
            Assert.Contains("JwtAudience", result.MissingOrInvalidKeys);
        }

        [Fact]
        public async Task IdentityExtensions_ConfiguresFallbackPolicy()
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["JWTSecret"] = TestJwtSecret,
                    ["JwtIssuer"] = TestIssuer,
                    ["JwtAudience"] = TestAudience
                })
                .Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddIdentityAuth(config);
            var sp = services.BuildServiceProvider();
            var policyProvider = sp.GetRequiredService<IAuthorizationPolicyProvider>();
            var fallback = await policyProvider.GetFallbackPolicyAsync();
            Assert.NotNull(fallback);
        }
    }
}
