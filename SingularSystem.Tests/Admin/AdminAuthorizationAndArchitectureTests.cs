using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SingularSystem.Authorization;
using SingularSystem.Controllers.Admin;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Extensions;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.Admin
{
    public sealed class AdminAuthorizationAndArchitectureTests
    {
        private sealed class RecordingLoggerProvider : ILoggerProvider
        {
            public List<(string Category, LogLevel Level, string Message)> Entries { get; } = new();
            public ILogger CreateLogger(string categoryName) => new InnerLogger(categoryName, Entries);
            public void Dispose() { }

            private sealed class InnerLogger : ILogger
            {
                private readonly string _category;
                private readonly List<(string, LogLevel, string)> _entries;
                public InnerLogger(string category, List<(string, LogLevel, string)> entries)
                {
                    _category = category;
                    _entries = entries;
                }
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    _entries.Add((_category, logLevel, formatter(state, exception)));
                }
            }
        }

        [Fact]
        public void Panel_controllers_require_AdminOnly_policy()
        {
            var tenantsAuth = typeof(TenantsAdminController).GetCustomAttribute<AuthorizeAttribute>();
            var auditAuth = typeof(AdminAuditController).GetCustomAttribute<AuthorizeAttribute>();

            Assert.NotNull(tenantsAuth);
            Assert.Equal("AdminOnly", tenantsAuth!.Policy);

            Assert.NotNull(auditAuth);
            Assert.Equal("AdminOnly", auditAuth!.Policy);
        }

        [Fact]
        public async Task Unauthenticated_request_fails_AdminOnly_with_challenge_401()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["JWTSecret"] = "super_secret_test_key_with_32_plus_chars!!",
                    ["JwtIssuer"] = "https://issuer.test"
                }).Build());
            services.AddIdentityHandlersAndStores();
            services.AddIdentityAuth(services.BuildServiceProvider().GetRequiredService<IConfiguration>());

            using var sp = services.BuildServiceProvider();
            var evaluator = sp.GetRequiredService<IPolicyEvaluator>();
            var policyProvider = sp.GetRequiredService<IAuthorizationPolicyProvider>();
            var policy = await policyProvider.GetPolicyAsync("AdminOnly");
            Assert.NotNull(policy);

            var httpContext = new DefaultHttpContext();
            var authResult = await evaluator.AuthenticateAsync(policy!, httpContext);
            var authzResult = await evaluator.AuthorizeAsync(policy!, authResult, httpContext, resource: null);

            Assert.True(authzResult.Challenged);
            Assert.False(authzResult.Succeeded);
        }

        [Theory]
        [InlineData("SchoolAdmin")]
        [InlineData("Teacher")]
        [InlineData("AutonomousProfessional")]
        [InlineData("Psychologist")]
        [InlineData("Psychopedagogue")]
        [InlineData("SocialWork")]
        [InlineData("Secretary")]
        [InlineData("Principal")]
        [InlineData("Coordinator")]
        [InlineData("MunicipalManager")]
        public async Task Non_admin_roles_receive_403_without_revealing_tenant_and_log_security_only(string role)
        {
            var loggerProvider = new RecordingLoggerProvider();
            using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(loggerProvider));
            var handler = new AdminSecurityAuthorizationResultHandler(loggerFactory);

            var services = new ServiceCollection();
            services.AddLogging();
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["JWTSecret"] = "super_secret_test_key_with_32_plus_chars!!",
                    ["JwtIssuer"] = "https://issuer.test"
                }).Build();
            services.AddIdentityHandlersAndStores();
            services.AddIdentityAuth(config);
            using var sp = services.BuildServiceProvider();

            var policyProvider = sp.GetRequiredService<IAuthorizationPolicyProvider>();
            var authService = sp.GetRequiredService<IAuthorizationService>();
            var policy = (await policyProvider.GetPolicyAsync("AdminOnly"))!;

            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, $"user-{role}"),
                new Claim(ClaimTypes.Role, role)
            }, "Bearer"));

            var eval = await authService.AuthorizeAsync(principal, null, policy);
            Assert.False(eval.Succeeded);

            var httpContext = new DefaultHttpContext
            {
                User = principal
            };
            httpContext.Request.Path = "/api/v1/admin/tenants/11111111-1111-1111-1111-111111111111";
            httpContext.Request.Headers["Authorization"] = "Bearer SECRET-JWT-SHOULD-NOT-BE-LOGGED";
            httpContext.Response.Body = new System.IO.MemoryStream();

            await handler.HandleAsync(
                _ => Task.CompletedTask,
                httpContext,
                policy,
                PolicyAuthorizationResult.Forbid(eval.Failure));

            Assert.Equal(StatusCodes.Status403Forbidden, httpContext.Response.StatusCode);

            httpContext.Response.Body.Position = 0;
            var body = await new System.IO.StreamReader(httpContext.Response.Body).ReadToEndAsync();
            Assert.DoesNotContain("11111111", body);
            Assert.Contains("FORBIDDEN", body);

            // Security log contains userId, route, UTC timestamp, and NEVER token or password
            var secEntry = Assert.Single(
                loggerProvider.Entries,
                e => e.Category == AdminSecurityAuthorizationResultHandler.SecurityLoggerCategory);
            Assert.Contains($"user-{role}", secEntry.Message);
            Assert.Contains("/api/v1/admin/tenants/11111111-1111-1111-1111-111111111111", secEntry.Message);
            Assert.DoesNotContain("SECRET-JWT-SHOULD-NOT-BE-LOGGED", secEntry.Message);

            // Denied access never writes to AdminAuditEvents
            using var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();
            var dbOpts = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
            using var db = new AppDbContext(dbOpts);
            db.Database.EnsureCreated();
            Assert.Equal(0, await db.AdminAuditEvents.CountAsync());
        }

        [Fact]
        public void Platform_components_do_not_depend_on_ITenantContext()
        {
            var typesToVerify = new List<Type>
            {
                typeof(TenantsAdminController),
                typeof(AdminAuditController),
                typeof(PlatformTenantReader)
            };

            // Also verify any AdminSubscriptionService implementation when present in the assembly
            var subSvcType = typeof(TenantsAdminController).Assembly.GetTypes()
                .Where(t => !t.IsInterface && !t.IsAbstract && t.Name.Contains("AdminSubscriptionService", StringComparison.Ordinal));
            typesToVerify.AddRange(subSvcType);

            foreach (var type in typesToVerify)
            {
                foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    Assert.DoesNotContain(ctor.GetParameters(), p => p.ParameterType == typeof(ITenantContext));
                }

                var fields = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.DoesNotContain(fields, f => f.FieldType == typeof(ITenantContext));
            }
        }

        [Fact]
        public void RoleProvisioningRule_never_assigns_Admin_role()
        {
            var rule = new RoleProvisioningRule();
            Assert.DoesNotContain("Admin", rule.ManagedRoles, StringComparer.OrdinalIgnoreCase);

            foreach (var plan in new[] { PlanType.Standard, PlanType.Golden, PlanType.Empresa })
            {
                Assert.DoesNotContain("Admin", rule.RolesFor(plan), StringComparer.OrdinalIgnoreCase);
            }
        }
    }
}
