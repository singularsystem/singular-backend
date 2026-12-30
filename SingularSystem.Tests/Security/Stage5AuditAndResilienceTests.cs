using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Configuration;
using SingularSystem.Controllers;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Filters;
using SingularSystem.Infrastructure.Interceptors;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.Security
{
    public sealed class Stage5AuditAndResilienceTests
    {
        private sealed class FakeHostEnvironment : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = Environments.Production;
            public string ApplicationName { get; set; } = "SingularSystem";
            public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }

        private sealed class FakeTenantContext : ITenantContext
        {
            public string? TenantId { get; init; }
            public bool IsPrivatePlan { get; init; }
            public Domain.Plans.PlanSubscription? Subscription { get; init; }
        }

        private static AppDbContext CreateInMemoryDbWithImmutability()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"stage5_{Guid.NewGuid():N}")
                .AddInterceptors(SecurityAuditImmutabilityInterceptor.Instance)
                .Options;
            return new AppDbContext(options);
        }

        [Fact]
        public async Task SecurityAuditEvent_is_immutable_on_update_and_delete()
        {
            await using var db = CreateInMemoryDbWithImmutability();
            var ev = new SecurityAuditEvent
            {
                EventType = "LoginSuccess",
                Outcome = "Success",
                ActorUserId = "u-1",
                IpAddress = "127.0.0.1",
                CorrelationId = "trace-1"
            };
            db.SecurityAuditEvents.Add(ev);
            await db.SaveChangesAsync();

            // UPDATE must fail
            ev.Outcome = "Tampered";
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

            // Reset state and attempt DELETE -> must fail
            db.Entry(ev).State = EntityState.Unchanged;
            db.SecurityAuditEvents.Remove(ev);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }

        [Fact]
        public async Task ClinicalAccessAuditFilter_records_AdminClinicalRead_and_ClinicalAccess()
        {
            await using var db = CreateInMemoryDbWithImmutability();
            var logger = new SecurityAuditLogger(db, NullLogger<SecurityAuditLogger>.Instance);
            var tenant = new FakeTenantContext { TenantId = "tenant-1", IsPrivatePlan = true };
            var filter = new ClinicalAccessAuditFilter("Student", "id", logger, tenant);

            var adminPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-1"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"));

            var httpContext = new DefaultHttpContext { User = adminPrincipal };
            httpContext.Request.Method = "GET";
            httpContext.Request.Path = "/api/v1/students/123";
            httpContext.Request.Headers.UserAgent = "Stage5TestAgent/1.0";
            httpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
            httpContext.TraceIdentifier = "trace-clinical-1";

            var routeData = new RouteData();
            routeData.Values["id"] = "student-123";

            var actionContext = new ActionContext(httpContext, routeData, new ActionDescriptor());
            var execContext = new ActionExecutingContext(
                actionContext,
                new List<IFilterMetadata>(),
                new Dictionary<string, object?>(),
                controller: new object());

            await filter.OnActionExecutionAsync(execContext, () =>
                Task.FromResult(new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), new object())
                {
                    Result = new OkObjectResult(new { ok = true })
                }));

            var recorded = await db.SecurityAuditEvents.SingleAsync();
            Assert.Equal("AdminClinicalRead", recorded.EventType);
            Assert.Equal("Student", recorded.TargetEntityType);
            Assert.Equal("student-123", recorded.TargetEntityId);
            Assert.Equal("admin-1", recorded.ActorUserId);
            Assert.Equal("127.0.0.1", recorded.IpAddress);
            Assert.Equal("Stage5TestAgent/1.0", recorded.UserAgent);
            Assert.Equal("trace-clinical-1", recorded.CorrelationId);
        }

        [Fact]
        public async Task CheckoutAuditController_GetEventPayload_requires_reason_when_reveal_is_true()
        {
            using var h = new CheckoutTestHarness();
            var audit = await h.AuditTrail.RecordReceptionAsync(
                gateway: "Kiwify",
                externalOrderId: "ord-reveal-1",
                eventType: "order_approved",
                sourceIp: "127.0.0.1",
                result: CheckoutAuditEvent.ResultAceito,
                rawPayload: System.Text.Encoding.UTF8.GetBytes("""{"order_id":"ord-reveal-1","Customer":{"email":"a@b.com"}}"""));
            var auditId = audit.Id;

            var controller = new CheckoutAuditController(h.Db, h.AuditTrail, h.Scheduler)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                            new Claim(ClaimTypes.Role, "Admin")
                        }, "TestAuth"))
                    }
                }
            };

            var missingReason = await controller.GetEventPayload(auditId, reveal: true, reason: null);
            var missingObj = Assert.IsType<BadRequestObjectResult>(missingReason);
            Assert.Equal("REASON_REQUIRED", Assert.IsType<ApiResponse<object>>(missingObj.Value).ErrorCode);

            var shortReason = await controller.GetEventPayload(auditId, reveal: true, reason: "curto");
            Assert.IsType<BadRequestObjectResult>(shortReason);

            var validReveal = await controller.GetEventPayload(auditId, reveal: true, reason: "Verificação de suporte ticket #98765");
            Assert.IsType<OkObjectResult>(validReveal);
        }

        [Theory]
        [InlineData(typeof(AdminIssuerProfileController), "UpdateProfile", "AdminUpdateIssuerProfile")]
        [InlineData(typeof(AdminIssuerProfileController), "UploadLogo", "AdminUploadIssuerLogo")]
        [InlineData(typeof(NeckBookAdminController), "UpsertConfig", "AdminUpsertNeckBookConfig")]
        [InlineData(typeof(CheckoutAuditController), "CreateBlockRelease", "CreateBlockRelease")]
        [InlineData(typeof(CheckoutAuditController), "MarkBlockedPurchaseRefunded", "MarkBlockedPurchaseRefunded")]
        public void Sensitive_admin_mutations_require_AdminAuditedAttribute(Type controllerType, string methodName, string expectedAction)
        {
            var method = controllerType.GetMethod(methodName);
            Assert.NotNull(method);
            var attr = method!.GetCustomAttribute<AdminAuditedAttribute>();
            Assert.NotNull(attr);
            Assert.Equal(expectedAction, attr!.Arguments![0]);
        }

        [Fact]
        public void Core_controllers_do_not_return_raw_exception_messages_in_HTTP_responses()
        {
            var controllersDir = FindControllersDirectory();
            var files = new[]
            {
                "UsersController.cs",
                "StudentsController.cs",
                "SchoolsController.cs",
                "PAEEsController.cs",
                "PortageController.cs",
                "ReportAEEController.cs",
                "ReportsController.cs",
                "StatisticsController.cs"
            };

            var leakPattern = new Regex(@"(Message\s*=\s*.*ex\.Message|message\s*=\s*ex\.Message|message\s*=\s*dbEx\.)", RegexOptions.Compiled);
            var violations = new List<string>();

            foreach (var file in files)
            {
                var path = Path.Combine(controllersDir, file);
                var lines = System.IO.File.ReadAllLines(path);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (leakPattern.IsMatch(lines[i]))
                    {
                        violations.Add($"{file}:{i + 1}: {lines[i].Trim()}");
                    }
                }
            }

            Assert.Empty(violations);
        }

        [Fact]
        public void DataProtectionStartupHelper_fails_fast_in_Production_when_directory_missing()
        {
            var services = new ServiceCollection();
            var missingDir = Path.Combine(Path.GetTempPath(), $"dp_missing_{Guid.NewGuid():N}");
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DataProtection:KeysDirectory"] = missingDir
                })
                .Build();

            Assert.Throws<InvalidOperationException>(() =>
                DataProtectionStartupHelper.ConfigurePersistentDataProtection(
                    services,
                    config,
                    new FakeHostEnvironment { EnvironmentName = Environments.Production }));
        }

        [Fact]
        public void DataProtectionStartupHelper_succeeds_in_Production_when_directory_is_writable()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"dp_ok_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var services = new ServiceCollection();
                var config = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["DataProtection:KeysDirectory"] = tempDir
                    })
                    .Build();

                var builder = DataProtectionStartupHelper.ConfigurePersistentDataProtection(
                    services,
                    config,
                    new FakeHostEnvironment { EnvironmentName = Environments.Production });
                Assert.NotNull(builder);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Theory]
        [InlineData("SingularSystem", true)]
        [InlineData("Singular_Prod-01", true)]
        [InlineData("db; DROP TABLE Users;--", false)]
        [InlineData("", false)]
        public void SqlServerBackupService_validates_database_name_strictly(string dbName, bool expected)
        {
            Assert.Equal(expected, SqlServerBackupService.IsSafeDatabaseName(dbName));
        }

        private static string FindControllersDirectory()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var c1 = Path.Combine(dir.FullName, "SingularSystem", "Controllers");
                if (Directory.Exists(c1)) return c1;
                var c2 = Path.Combine(dir.FullName, "singular-backend", "SingularSystem", "Controllers");
                if (Directory.Exists(c2)) return c2;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Controllers directory not found");
        }
    }
}
