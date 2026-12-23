using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Controllers;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Extensions;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;
using SingularSystem.Tests.TestHelpers;
using Xunit;

namespace SingularSystem.Tests
{
    public sealed class HardeningPhase4Tests
    {
        private sealed record CapturedLog(LogLevel Level, Exception? Exception, string Message);

        private sealed class RecordingLogger : ILogger
        {
            public List<CapturedLog> Entries { get; } = new();

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                Entries.Add(new CapturedLog(logLevel, exception, formatter(state, exception)));
            }
        }

        private sealed class ThrowingConfiguration : IConfiguration
        {
            private readonly string _secretMessage;
            public ThrowingConfiguration(string secretMessage) => _secretMessage = secretMessage;

            public string? this[string key]
            {
                get => key == "IntegrationSettings:ApiKey" ? "valid-key" : throw new InvalidOperationException(_secretMessage);
                set => throw new NotSupportedException();
            }

            public IEnumerable<IConfigurationSection> GetChildren() => Array.Empty<IConfigurationSection>();
            public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() => throw new NotSupportedException();
            public IConfigurationSection GetSection(string key) => throw new InvalidOperationException(_secretMessage);
        }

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

        [Theory]
        [InlineData("minha-chave-123", "minha-chave-123", true)]
        [InlineData("minha-chave-123", "minha-chave-124", false)]
        [InlineData("minha-chave-123", "minha-chave-12", false)]
        [InlineData("minha-chave-123", "MINHA-CHAVE-123", false)]
        [InlineData("minha-chave-123", "", false)]
        [InlineData("minha-chave-123", null, false)]
        [InlineData("", "minha-chave-123", false)]
        [InlineData(null, "minha-chave-123", false)]
        public void IntegrationsController_IsApiKeyMatch_ValidatesInConstantTime_AndRejectsInvalidOrDifferentLength(
            string? expected,
            string? provided,
            bool shouldMatch)
        {
            Assert.Equal(shouldMatch, IntegrationsController.IsApiKeyMatch(expected, provided));
        }

        [Fact]
        public async Task IntegrationsController_GetActivitiesSummary_RejectsInvalidApiKey_With401()
        {
            var db = PdfServiceTestFactory.CreateDbContext();
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["IntegrationSettings:ApiKey"] = "expected-secret-key"
                })
                .Build();

            var controller = new IntegrationsController(db, config, NullLogger<IntegrationsController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var missingResult = await controller.GetActivitiesSummary("PI", "Teresina", 2026, 12);
            Assert.IsType<UnauthorizedObjectResult>(missingResult);

            controller.ControllerContext.HttpContext.Request.Headers["X-Api-Key"] = "wrong-secret-key";
            var invalidResult = await controller.GetActivitiesSummary("PI", "Teresina", 2026, 12);
            Assert.IsType<UnauthorizedObjectResult>(invalidResult);
        }

        [Fact]
        public async Task IntegrationsController_GetActivitiesSummary_DoesNotExposeExceptionMessage_OnFailure()
        {
            const string secretDetail = "SECRET_DB_INTERNAL_DETAIL";
            var db = PdfServiceTestFactory.CreateDbContext();
            await db.DisposeAsync(); // Força ObjectDisposedException ao consultar Schools

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["IntegrationSettings:ApiKey"] = "expected-secret-key"
                })
                .Build();

            var controller = new IntegrationsController(db, config, NullLogger<IntegrationsController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            controller.ControllerContext.HttpContext.Request.Headers["X-Api-Key"] = "expected-secret-key";

            var result = await controller.GetActivitiesSummary("PI", "Teresina", 2026, 12);
            var badRequest = Assert.IsType<BadRequestObjectResult>(result);
            var body = Assert.IsType<ApiResponse<object>>(badRequest.Value);

            Assert.False(body.Success);
            Assert.Equal("Erro ao obter dados de integração.", body.Message);
            Assert.DoesNotContain("ObjectDisposed", body.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secretDetail, body.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData("X-Webhook-Token")]
        [InlineData("x-webhook-token")]
        [InlineData("X-WEBHOOK-TOKEN")]
        public void LogSanitizer_RedactsGreennWebhookTokenHeader(string headerName)
        {
            var sanitized = LogSanitizer.SanitizeHeader(headerName, "meu-token-greenn-super-secreto");
            Assert.Equal("[REDACTED]", sanitized);
        }

        [Fact]
        public void LogSanitizer_LogSanitizedException_DoesNotPassRawExceptionOrSecretsToLogger()
        {
            var logger = new RecordingLogger();
            var ex = new InvalidOperationException(
                "Falha com password=SuperSecret123! Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.abc.def email=maria.silva@exemplo.com");

            LogSanitizer.LogSanitizedException(logger, "/api/v1/teste", ex);

            var entry = Assert.Single(logger.Entries);
            Assert.Equal(LogLevel.Error, entry.Level);
            Assert.Null(entry.Exception);
            Assert.Contains("InvalidOperationException", entry.Message);
            Assert.DoesNotContain("SuperSecret123!", entry.Message);
            Assert.DoesNotContain("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9", entry.Message);
            Assert.DoesNotContain("maria.silva@exemplo.com", entry.Message);
        }

        [Fact]
        public async Task UsersController_Login_DoesNotExposeExceptionMessage_OnUnexpectedError()
        {
            const string internalFailure = "INTERNAL_JWT_FAILURE_XYZ";
            var dbName = $"phase4-login-err-{Guid.NewGuid()}";
            var validConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["JWTSecret"] = "TEST_ONLY_PHASE4_JWT_SECRET_32_BYTES_MIN!",
                    ["JwtIssuer"] = "SingularSystem_Test",
                    ["JwtAudience"] = "SingularSystem_Test"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHttpContextAccessor();
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
            services.AddIdentityHandlersAndStores()
                    .ConfigureIdentityOptions()
                    .AddIdentityAuth(validConfig);

            var sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<AppDbContext>();
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
            var signInManager = sp.GetRequiredService<SignInManager<ApplicationUser>>();
            var authService = sp.GetRequiredService<IAuthorizationService>();
            var httpContextAccessor = sp.GetRequiredService<IHttpContextAccessor>();

            var httpContext = new DefaultHttpContext { RequestServices = sp };
            httpContextAccessor.HttpContext = httpContext;

            await roleManager.CreateAsync(new IdentityRole("Teacher"));
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid().ToString(),
                UserName = "erro@teste.com",
                Email = "erro@teste.com",
                EmailConfirmed = true,
                FullName = "Usuário Erro Fase 4",
                DateOfBirth = new DateTime(1990, 1, 1),
                Address = "Rua 1",
                City = "SP",
                State = "SP",
                IsActive = true
            };
            await userManager.CreateAsync(user, "Teste@123");
            await userManager.AddToRoleAsync(user, "Teacher");

            var notifService = new NotificationService(db, NullLogger<NotificationService>.Instance, new FakeHubContext(), userManager);
            var throwingConfig = new ThrowingConfiguration(internalFailure);

            var controller = new UsersController(
                userManager,
                roleManager,
                signInManager,
                NullLogger<UsersController>.Instance,
                db,
                notifService,
                throwingConfig,
                authService,
                new DummyPlanService(),
                new DummyTenantContext(),
                new DummyTenantUserService(),
                new DummyProfessionalConfigService())
            {
                ControllerContext = new ControllerContext { HttpContext = httpContext }
            };

            var result = await controller.Login(new LoginRequest { Email = "erro@teste.com", Password = "Teste@123" });
            var badRequest = Assert.IsType<BadRequestObjectResult>(result);
            var body = Assert.IsType<ApiResponse<object>>(badRequest.Value);

            Assert.False(body.Success);
            Assert.Equal("Ocorreu um erro no login do usuário.", body.Message);
            Assert.DoesNotContain(internalFailure, body.Message);
        }
    }
}
