using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SingularSystem.Controllers;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Filters;
using SingularSystem.Infrastructure.Plans;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.Admin
{
    public sealed class AdminAuditActionFilterTests
    {
        private sealed class RecordingAuditFilterLogger : ILogger<AdminAuditActionFilter>
        {
            public List<(LogLevel Level, string Message)> Entries { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Entries.Add((logLevel, formatter(state, exception)));
        }

        private sealed class FakeTenantContext : ITenantContext
        {
            public string? TenantId { get; set; }
            public bool IsPrivatePlan { get; set; }
            public PlanSubscription? Subscription => null;
        }

        private sealed class ThrowingAuditService : IAdminAuditService
        {
            public void Append(string actorUserId, string actorEmail, string tenantId, string action, object? before, object? after, string reason, string correlationId)
                => throw new InvalidOperationException("Simulated audit failure");

            public Task AppendAndSaveAsync(string actorUserId, string actorEmail, string tenantId, string action, object? before, object? after, string? reason, string correlationId, CancellationToken ct = default)
                => throw new InvalidOperationException("Simulated DB audit failure");

            public Task<(IReadOnlyList<AdminAuditEventDto> Items, int Total)> QueryAsync(string? tenantId, string? actorUserId, string? action, DateTime? fromUtc, DateTime? toUtc, int page, int pageSize, CancellationToken ct = default)
                => throw new NotImplementedException();

            public Task<IReadOnlyList<AdminAuditEventDto>> GetRecentForTenantAsync(string tenantId, int take, CancellationToken ct = default)
                => throw new NotImplementedException();
        }

        private static ActionExecutingContext BuildContext(string? tenantId, string? id, string? jsonBody)
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = HttpMethods.Put;
            httpContext.Request.ContentType = "application/json";
            var bytes = Encoding.UTF8.GetBytes(jsonBody ?? string.Empty);
            httpContext.Request.Body = new MemoryStream(bytes);
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-id-1"),
                new Claim(ClaimTypes.Email, "admin@singularsystem.com.br")
            }, "Test"));

            var routeData = new RouteData();
            if (tenantId is not null) routeData.Values["tenantId"] = tenantId;
            if (id is not null) routeData.Values["id"] = id;

            var actionContext = new ActionContext(httpContext, routeData, new ControllerActionDescriptor());
            return new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());
        }

        [Fact]
        public async Task Put_professional_config_without_reason_succeeds_and_records_single_audit_event()
        {
            using var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
            using var db = new AppDbContext(options);
            db.Database.EnsureCreated();

            var profRepo = new TenantProfessionalConfigRepository(db);
            var profSvc = new TenantProfessionalConfigService(profRepo);
            var auditSvc = new AdminAuditService(db);
            var controller = new TenantsController(profSvc, new FakeTenantContext());
            var filter = new AdminAuditActionFilter(
                "UpdateProfessionalConfig",
                auditSvc,
                profSvc,
                db,
                new RecordingAuditFilterLogger());

            var body = "{\"psychologistEnabled\":true,\"psychopedagogueEnabled\":false,\"socialWorkEnabled\":true}";
            var ctx = BuildContext("tenant-prof-1", null, body);
            controller.ControllerContext = new ControllerContext(ctx);

            IActionResult? actionResult = null;
            await filter.OnActionExecutionAsync(ctx, async () =>
            {
                actionResult = await controller.UpdateTenantProfessionalConfigByAdmin(
                    "tenant-prof-1",
                    new ProfessionalConfigDto(true, false, true));
                return new ActionExecutedContext(ctx, new List<IFilterMetadata>(), controller) { Result = actionResult };
            });

            Assert.IsType<OkObjectResult>(actionResult);

            var events = await db.AdminAuditEvents.AsNoTracking().ToListAsync();
            Assert.Single(events);
            Assert.Equal("UpdateProfessionalConfig", events[0].Action);
            Assert.Equal("tenant-prof-1", events[0].TenantId);
            Assert.Equal("(não informado)", events[0].Reason);
            Assert.Contains("\"socialWorkEnabled\":false", events[0].BeforeJson);
            Assert.Contains("\"socialWorkEnabled\":true", events[0].AfterJson);
        }

        [Fact]
        public async Task Post_reprocess_records_audit_event_without_changing_response_body()
        {
            using var harness = new CheckoutTestHarness();

            var evId = Guid.NewGuid();
            harness.Db.CheckoutAuditEvents.Add(new CheckoutAuditEvent
            {
                Id = evId,
                ReceivedAtUtc = DateTime.UtcNow,
                Gateway = "Kiwify",
                ExternalOrderId = "ord-reproc-1",
                EventType = "order_approved",
                Result = CheckoutAuditEvent.ResultAceito,
                EncryptedPayload = new byte[] { 1, 2 }
            });
            await harness.Db.SaveChangesAsync();

            var controller = new CheckoutAuditController(harness.Db, harness.AuditTrail, harness.Scheduler);
            var profSvc = new TenantProfessionalConfigService(new TenantProfessionalConfigRepository(harness.Db));
            var auditSvc = new AdminAuditService(harness.Db);
            var filter = new AdminAuditActionFilter(
                "ReprocessCheckoutEvent",
                auditSvc,
                profSvc,
                harness.Db,
                new RecordingAuditFilterLogger());

            var ctx = BuildContext(null, evId.ToString(), "{\"reason\":\"Reprocessamento após correção do mapeamento.\"}");
            controller.ControllerContext = new ControllerContext(ctx);

            IActionResult? actionResult = null;
            await filter.OnActionExecutionAsync(ctx, async () =>
            {
                actionResult = await controller.ReprocessEvent(evId, CancellationToken.None);
                return new ActionExecutedContext(ctx, new List<IFilterMetadata>(), controller) { Result = actionResult };
            });

            var ok = Assert.IsType<OkObjectResult>(actionResult);
            var apiResp = Assert.IsType<ApiResponse<object>>(ok.Value);
            Assert.True(apiResp.Success);
            Assert.Equal("Evento enfileirado para reprocessamento manual.", apiResp.Message);

            var auditEvents = await harness.Db.AdminAuditEvents.AsNoTracking().ToListAsync();
            Assert.Single(auditEvents);
            Assert.Equal("ReprocessCheckoutEvent", auditEvents[0].Action);
            Assert.Equal("Reprocessamento após correção do mapeamento.", auditEvents[0].Reason);
            Assert.Contains(evId.ToString(), auditEvents[0].AfterJson);
        }

        [Fact]
        public async Task Audit_persistence_failure_returns_500_and_logs_critical_without_undoing_operation()
        {
            using var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
            using var db = new AppDbContext(options);
            db.Database.EnsureCreated();

            var profRepo = new TenantProfessionalConfigRepository(db);
            var profSvc = new TenantProfessionalConfigService(profRepo);
            var logger = new RecordingAuditFilterLogger();
            var controller = new TenantsController(profSvc, new FakeTenantContext());
            var filter = new AdminAuditActionFilter(
                "UpdateProfessionalConfig",
                new ThrowingAuditService(),
                profSvc,
                db,
                logger);

            var ctx = BuildContext("tenant-crit-1", null, "{\"psychologistEnabled\":true,\"psychopedagogueEnabled\":true,\"socialWorkEnabled\":true}");
            controller.ControllerContext = new ControllerContext(ctx);

            ActionExecutedContext? executedContext = null;
            await filter.OnActionExecutionAsync(ctx, async () =>
            {
                var res = await controller.UpdateTenantProfessionalConfigByAdmin(
                    "tenant-crit-1",
                    new ProfessionalConfigDto(true, true, true));
                executedContext = new ActionExecutedContext(ctx, new List<IFilterMetadata>(), controller) { Result = res };
                return executedContext;
            });

            var objRes = Assert.IsType<ObjectResult>(executedContext?.Result);
            Assert.Equal(StatusCodes.Status500InternalServerError, objRes.StatusCode);

            // Operation persisted despite audit failure
            var cfg = await profSvc.GetEffectiveAsync("tenant-crit-1");
            Assert.True(cfg.SocialWorkEnabled);

            Assert.Contains(logger.Entries, e => e.Level == LogLevel.Critical && e.Message.Contains("tenant-crit-1"));
        }
    }
}
