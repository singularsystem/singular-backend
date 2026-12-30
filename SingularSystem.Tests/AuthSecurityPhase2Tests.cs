using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Authorization;
using SingularSystem.Controllers;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Tenancy;
using SingularSystem.DTOs.Users;
using SingularSystem.Extensions;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Tests.TestHelpers;
using Xunit;

namespace SingularSystem.Tests
{
    public sealed class AuthSecurityPhase2Tests
    {
        private const string TestJwtSecret = "TEST_ONLY_PHASE2_JWT_SECRET_32_BYTES_MIN!";
        private const string TestIssuer = "SingularSystem_Test";
        private const string TestAudience = "SingularSystem_Test";

        private sealed class DummyTenantContext : ITenantContext
        {
            public string? TenantId => null;
            public bool IsPrivatePlan => false;
            public PlanSubscription? Subscription => null;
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
            public Task<bool> IsTypeEnabledAsync(string tenantId, string type) => Task.FromResult(false);
        }

        private static (UsersController Controller, AppDbContext Db, UserManager<ApplicationUser> UserManager, RoleManager<IdentityRole> RoleManager, DefaultHttpContext HttpContext) CreateUsersController()
        {
            var dbName = $"auth-phase2-{Guid.NewGuid()}";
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
                new DummyTenantContext(),
                new DummyTenantUserService(),
                new DummyProfessionalConfigService())
            {
                ControllerContext = new ControllerContext { HttpContext = httpContext }
            };

            return (controller, db, userManager, roleManager, httpContext);
        }

        private static async Task<ApplicationUser> SeedUserAsync(
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole> roleManager,
            string email,
            string password,
            string role = "Teacher",
            bool isActive = true)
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
                FullName = "Usuário Teste Fase 2",
                DateOfBirth = new DateTime(1990, 1, 1),
                Address = "Rua Teste, 1",
                City = "São Paulo",
                State = "SP",
                IsActive = isActive
            };

            var createResult = await userManager.CreateAsync(user, password);
            Assert.True(createResult.Succeeded, string.Join("; ", createResult.Errors.Select(e => e.Description)));
            await userManager.AddToRoleAsync(user, role);
            return user;
        }

        private static ClaimsPrincipal PrincipalFromJwt(string jwt)
        {
            var token = new JwtSecurityTokenHandler().ReadJwtToken(jwt);
            return new ClaimsPrincipal(new ClaimsIdentity(token.Claims, "Bearer"));
        }

        [Fact]
        public void Login_HasAllowAnonymous_And_EnableRateLimitingLoginAttribute()
        {
            var method = typeof(UsersController).GetMethod(nameof(UsersController.Login));
            Assert.NotNull(method);

            Assert.NotNull(method!.GetCustomAttribute<AllowAnonymousAttribute>());
            var rateLimit = method.GetCustomAttribute<EnableRateLimitingAttribute>();
            Assert.NotNull(rateLimit);
            Assert.Equal("login", rateLimit!.PolicyName);
        }

        [Fact]
        public async Task Login_ReturnsUnifiedErrorMessage_ForUnknownInactiveAndWrongPassword()
        {
            var (controller, _, userManager, roleManager, _) = CreateUsersController();
            await SeedUserAsync(userManager, roleManager, "ativo@teste.com", "Teste@123", isActive: true);
            await SeedUserAsync(userManager, roleManager, "inativo@teste.com", "Teste@123", isActive: false);

            var unknownRes = await controller.Login(new LoginRequest { Email = "naoexiste@teste.com", Password = "Errada@123" });
            var inactiveRes = await controller.Login(new LoginRequest { Email = "inativo@teste.com", Password = "Teste@123" });
            var wrongPwdRes = await controller.Login(new LoginRequest { Email = "ativo@teste.com", Password = "Errada@123" });

            var unknownBody = Assert.IsType<ApiResponse<object>>(Assert.IsType<BadRequestObjectResult>(unknownRes).Value);
            var inactiveBody = Assert.IsType<ApiResponse<object>>(Assert.IsType<BadRequestObjectResult>(inactiveRes).Value);
            var wrongPwdBody = Assert.IsType<ApiResponse<object>>(Assert.IsType<BadRequestObjectResult>(wrongPwdRes).Value);

            Assert.Equal("Usuário ou senha incorretos", unknownBody.Message);
            Assert.Equal("Usuário ou senha incorretos", inactiveBody.Message);
            Assert.Equal("Usuário ou senha incorretos", wrongPwdBody.Message);
        }

        [Fact]
        public async Task Login_RateLimiterPolicy_RejectsAfter20RequestsFromSameIp()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            builder.Services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.OnRejected = async (context, cancellationToken) =>
                {
                    context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    context.HttpContext.Response.Headers.RetryAfter = "900";
                    await context.HttpContext.Response.WriteAsync("{\"success\":false}", cancellationToken);
                };
                options.AddPolicy("login", httpContext =>
                {
                    var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                    return RateLimitPartition.GetFixedWindowLimiter(
                        remoteIp,
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 20,
                            Window = TimeSpan.FromMinutes(15),
                            QueueLimit = 0
                        });
                });
            });

            var app = builder.Build();
            app.UseRateLimiter();
            app.MapPost("/api/v1/users/login", () => Results.Ok()).RequireRateLimiting("login");

            await app.StartAsync();
            try
            {
                var baseUri = new Uri(app.Urls.First());
                using var client = new HttpClient { BaseAddress = baseUri };

                for (var i = 0; i < 20; i++)
                {
                    var okResp = await client.PostAsync("/api/v1/users/login", new StringContent("{}"));
                    Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
                }

                var limitedResp = await client.PostAsync("/api/v1/users/login", new StringContent("{}"));
                Assert.Equal(HttpStatusCode.TooManyRequests, limitedResp.StatusCode);
                Assert.True(limitedResp.Headers.Contains("Retry-After"));
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }

        [Fact]
        public void CheckEmailAvailability_RequiresAuthorizedRolePolicy_AndNoAllowAnonymous()
        {
            var method = typeof(UsersController).GetMethod(nameof(UsersController.CheckEmailAvailability));
            Assert.NotNull(method);

            Assert.Null(method!.GetCustomAttribute<AllowAnonymousAttribute>());
            var authorizeAttrs = method.GetCustomAttributes<AuthorizeAttribute>().ToList();
            Assert.Contains(authorizeAttrs, a => string.Equals(a.Policy, "AdminOrMunicipalManagerOrSchoolAdmin", StringComparison.Ordinal));
        }

        [Fact]
        public void Logout_HasAuthorizeAttribute()
        {
            var method = typeof(UsersController).GetMethod(nameof(UsersController.Logout));
            Assert.NotNull(method);

            var authorizeAttr = method!.GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(authorizeAttr);
        }

        [Fact]
        public async Task Login_EmitsSecurityStampClaim_And_Logout_RevokesPreviousToken()
        {
            var (controller, _, userManager, roleManager, httpContext) = CreateUsersController();
            var user = await SeedUserAsync(userManager, roleManager, "logout@teste.com", "Teste@123");

            var loginRes = await controller.Login(new LoginRequest { Email = "logout@teste.com", Password = "Teste@123" });
            var okResult = Assert.IsType<OkObjectResult>(loginRes);
            var body = Assert.IsType<ApiResponse<LoginResponse>>(okResult.Value);
            Assert.True(body.Success);
            Assert.NotNull(body.Data);

            var jwt = body.Data!.Token;
            var parsed = new JwtSecurityTokenHandler().ReadJwtToken(jwt);
            var stampClaim = parsed.Claims.FirstOrDefault(c => c.Type == TenantClaimTypes.SecurityStamp)?.Value;

            var reloadedBeforeLogout = await userManager.FindByIdAsync(user.Id);
            Assert.NotNull(reloadedBeforeLogout);
            Assert.False(string.IsNullOrEmpty(stampClaim));
            Assert.Equal(reloadedBeforeLogout!.SecurityStamp, stampClaim);

            var principal = PrincipalFromJwt(jwt);
            Assert.True(IdentityExtensions.IsSecurityStampValid(principal, reloadedBeforeLogout));

            // Executa Logout autenticado como o usuário
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Role, "Teacher")
            }, "Bearer"));

            var logoutRes = await controller.Logout();
            Assert.IsType<OkObjectResult>(logoutRes);

            var reloadedAfterLogout = await userManager.FindByIdAsync(user.Id);
            Assert.NotNull(reloadedAfterLogout);
            Assert.NotEqual(stampClaim, reloadedAfterLogout!.SecurityStamp);
            Assert.False(IdentityExtensions.IsSecurityStampValid(principal, reloadedAfterLogout));
        }

        [Fact]
        public async Task ResetPassword_SelfChange_RevokesOldToken_And_ReturnsFreshValidToken()
        {
            var (controller, _, userManager, roleManager, httpContext) = CreateUsersController();
            var user = await SeedUserAsync(userManager, roleManager, "troca@teste.com", "Teste@123");

            var loginRes = await controller.Login(new LoginRequest { Email = "troca@teste.com", Password = "Teste@123" });
            var oldJwt = Assert.IsType<ApiResponse<LoginResponse>>(Assert.IsType<OkObjectResult>(loginRes).Value).Data!.Token;
            var oldPrincipal = PrincipalFromJwt(oldJwt);

            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Role, "Teacher")
            }, "Bearer"));

            var resetRes = await controller.ResetPassword(new ResetPassword
            {
                ID = user.Id,
                CurrentPassword = "Teste@123",
                NewPassword = "Nova@1234",
                ConfirmNewPassword = "Nova@1234"
            });

            var okReset = Assert.IsType<OkObjectResult>(resetRes);
            var body = Assert.IsType<ApiResponse<object>>(okReset.Value);
            Assert.True(body.Success);
            Assert.NotNull(body.Data);

            var json = JsonSerializer.Serialize(body.Data);
            using var doc = JsonDocument.Parse(json);
            var newJwt = doc.RootElement.GetProperty("Token").GetString();
            Assert.False(string.IsNullOrWhiteSpace(newJwt));

            var reloaded = await userManager.FindByIdAsync(user.Id);
            Assert.NotNull(reloaded);

            Assert.False(IdentityExtensions.IsSecurityStampValid(oldPrincipal, reloaded));
            Assert.True(IdentityExtensions.IsSecurityStampValid(PrincipalFromJwt(newJwt!), reloaded));
        }

        [Fact]
        public async Task ResetPassword_AdminResettingOtherUser_RevokesTargetToken_AndDoesNotReturnToken()
        {
            var (controller, _, userManager, roleManager, httpContext) = CreateUsersController();
            var admin = await SeedUserAsync(userManager, roleManager, "admin-reset@teste.com", "Teste@123", role: "Admin");
            var target = await SeedUserAsync(userManager, roleManager, "alvo-reset@teste.com", "Teste@123", role: "Teacher");

            var targetLoginRes = await controller.Login(new LoginRequest { Email = "alvo-reset@teste.com", Password = "Teste@123" });
            var targetOldJwt = Assert.IsType<ApiResponse<LoginResponse>>(Assert.IsType<OkObjectResult>(targetLoginRes).Value).Data!.Token;
            var targetOldPrincipal = PrincipalFromJwt(targetOldJwt);

            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, admin.Id),
                new Claim(ClaimTypes.Role, "Admin")
            }, "Bearer"));

            var resetRes = await controller.ResetPassword(new ResetPassword
            {
                ID = target.Id,
                NewPassword = "Nova@1234",
                ConfirmNewPassword = "Nova@1234"
            });

            var okReset = Assert.IsType<OkObjectResult>(resetRes);
            var body = Assert.IsType<ApiResponse<object>>(okReset.Value);
            Assert.True(body.Success);
            Assert.Null(body.Data);

            var reloadedTarget = await userManager.FindByIdAsync(target.Id);
            Assert.NotNull(reloadedTarget);
            Assert.False(IdentityExtensions.IsSecurityStampValid(targetOldPrincipal, reloadedTarget));
        }
    }
}
