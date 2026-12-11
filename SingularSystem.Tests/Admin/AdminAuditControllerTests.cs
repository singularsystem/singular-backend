using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Controllers.Admin;
using SingularSystem.Domain.Audit;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Admin
{
    public sealed class AdminAuditControllerTests
    {
        private static (SqliteConnection Conn, AppDbContext Db, AdminAuditController Controller) CreateSut()
        {
            var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
            var db = new AppDbContext(options);
            db.Database.EnsureCreated();

            var svc = new AdminAuditService(db);
            var controller = new AdminAuditController(svc);
            return (conn, db, controller);
        }

        [Fact]
        public async Task Query_returns_events_in_descending_order_with_exact_stored_json_and_filters()
        {
            var (conn, db, controller) = CreateSut();
            await using var _ = conn;
            await using var __ = db;

            var t0 = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
            db.AdminAuditEvents.AddRange(
                new AdminAuditEvent
                {
                    Id = Guid.NewGuid(),
                    OccurredAtUtc = t0,
                    ActorUserId = "actor-1",
                    ActorEmail = "a1@ex.com",
                    TenantId = "tenant-a",
                    Action = "Suspend",
                    BeforeJson = "{\"status\":\"Active\"}",
                    AfterJson = "{\"status\":\"Suspended\"}",
                    Reason = "Motivo 1 válido com mais de 10 chars",
                    CorrelationId = "c1"
                },
                new AdminAuditEvent
                {
                    Id = Guid.NewGuid(),
                    OccurredAtUtc = t0.AddHours(2),
                    ActorUserId = "actor-2",
                    ActorEmail = "a2@ex.com",
                    TenantId = "tenant-b",
                    Action = "ChangePlan",
                    BeforeJson = "{\"plan\":\"Standard\"}",
                    AfterJson = "{\"plan\":\"Golden\"}",
                    Reason = "Motivo 2 válido com mais de 10 chars",
                    CorrelationId = "c2"
                },
                new AdminAuditEvent
                {
                    Id = Guid.NewGuid(),
                    OccurredAtUtc = t0.AddHours(5),
                    ActorUserId = "actor-1",
                    ActorEmail = "a1@ex.com",
                    TenantId = "tenant-a",
                    Action = "Reactivate",
                    BeforeJson = "{\"status\":\"Suspended\"}",
                    AfterJson = "{\"status\":\"Active\"}",
                    Reason = "Motivo 3 válido com mais de 10 chars",
                    CorrelationId = "c3"
                });
            await db.SaveChangesAsync();

            // 1. Sem filtros -> ordem decrescente + retentionPolicy
            var allOk = Assert.IsType<OkObjectResult>(await controller.Query());
            var allResp = Assert.IsType<ApiResponse<AdminAuditPageDto>>(allOk.Value);
            Assert.Equal(3, allResp.Data.Total);
            Assert.Equal(new[] { "Reactivate", "ChangePlan", "Suspend" }, allResp.Data.Items.Select(i => i.Action).ToArray());
            Assert.False(string.IsNullOrWhiteSpace(allResp.Data.RetentionPolicy));
            Assert.Equal("{\"status\":\"Suspended\"}", allResp.Data.Items[0].BeforeJson);

            // 2. Filtro tenantId
            var byTenant = Assert.IsType<OkObjectResult>(await controller.Query(tenantId: "tenant-b"));
            var byTenantResp = Assert.IsType<ApiResponse<AdminAuditPageDto>>(byTenant.Value);
            Assert.Single(byTenantResp.Data.Items);
            Assert.Equal("tenant-b", byTenantResp.Data.Items[0].TenantId);

            // 3. Filtro actorUserId
            var byActor = Assert.IsType<OkObjectResult>(await controller.Query(actorUserId: "actor-1"));
            var byActorResp = Assert.IsType<ApiResponse<AdminAuditPageDto>>(byActor.Value);
            Assert.Equal(2, byActorResp.Data.Total);

            // 4. Filtro action
            var byAction = Assert.IsType<OkObjectResult>(await controller.Query(action: "Suspend"));
            var byActionResp = Assert.IsType<ApiResponse<AdminAuditPageDto>>(byAction.Value);
            Assert.Single(byActionResp.Data.Items);

            // 5. Filtro fromUtc / toUtc
            var byRange = Assert.IsType<OkObjectResult>(await controller.Query(fromUtc: t0.AddHours(1), toUtc: t0.AddHours(3)));
            var byRangeResp = Assert.IsType<ApiResponse<AdminAuditPageDto>>(byRange.Value);
            Assert.Single(byRangeResp.Data.Items);
            Assert.Equal("ChangePlan", byRangeResp.Data.Items[0].Action);
        }

        [Fact]
        public async Task Query_returns_400_on_invalid_date_range_or_pagination()
        {
            var (conn, db, controller) = CreateSut();
            await using var _ = conn;
            await using var __ = db;

            var t1 = new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc);
            var badDate = Assert.IsType<BadRequestObjectResult>(await controller.Query(fromUtc: t1, toUtc: t1.AddHours(-1)));
            Assert.Equal("INVALID_DATE_RANGE", Assert.IsType<ApiResponse<object>>(badDate.Value).ErrorCode);

            var badPageSize = Assert.IsType<BadRequestObjectResult>(await controller.Query(pageSize: 51));
            Assert.Equal("INVALID_PAGE_SIZE", Assert.IsType<ApiResponse<object>>(badPageSize.Value).ErrorCode);

            var badPage = Assert.IsType<BadRequestObjectResult>(await controller.Query(page: 0));
            Assert.Equal("INVALID_PAGE", Assert.IsType<ApiResponse<object>>(badPage.Value).ErrorCode);
        }

        [Fact]
        public void AdminAuditController_exposes_no_update_or_delete_endpoints()
        {
            var methods = typeof(AdminAuditController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            Assert.DoesNotContain(methods, m => m.GetCustomAttribute<HttpPostAttribute>() is not null);
            Assert.DoesNotContain(methods, m => m.GetCustomAttribute<HttpPutAttribute>() is not null);
            Assert.DoesNotContain(methods, m => m.GetCustomAttribute<HttpPatchAttribute>() is not null);
            Assert.DoesNotContain(methods, m => m.GetCustomAttribute<HttpDeleteAttribute>() is not null);
            Assert.Single(methods, m => m.GetCustomAttribute<HttpGetAttribute>() is not null);
        }
    }
}
