using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Controllers.Admin;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Infrastructure.Plans;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Admin
{
    public sealed class PlatformTenantReaderIntegrationTests
    {
        private static ApplicationUser MakeUser(string id, string email, string fullName, string? tenantId, bool isActive = true) => new()
        {
            Id = id,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            FullName = fullName,
            TenantId = tenantId,
            IsActive = isActive,
            CreatedAt = DateTime.UtcNow.AddDays(-5),
            Address = string.Empty,
            City = string.Empty,
            State = string.Empty
        };

        [Fact]
        public async Task Seed_test_tenants_list_and_detail_omit_clinical_data_include_subordinates_match_GetCurrentAsync_and_cap_audit_at_20()
        {
            using var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
            using var db = new AppDbContext(options);
            db.Database.EnsureCreated();

            const string t1 = "11111111-1111-1111-1111-111111111111";
            const string t5 = "55555555-5555-5555-5555-555555555555";
            const string t9 = "99999999-9999-9999-9999-999999999999";

            var roleSchoolAdmin = new IdentityRole { Id = "r-sa", Name = "SchoolAdmin", NormalizedName = "SCHOOLADMIN" };
            var roleTeacher = new IdentityRole { Id = "r-t", Name = "Teacher", NormalizedName = "TEACHER" };
            db.Roles.AddRange(roleSchoolAdmin, roleTeacher);

            db.Users.AddRange(
                MakeUser(t1, "standard@singularsystem.com.br", "Prof. Standard", null),
                MakeUser(t5, "empresa.admin@singularsystem.com.br", "Diretoria Colégio Vanguarda", t5),
                MakeUser("sub-5-active", "sub.ativo@escola.com", "Profa. Subordinada Ativa", t5, isActive: true),
                MakeUser("sub-5-inactive", "sub.inativo@escola.com", "Prof. Subordinado Inativo", t5, isActive: false),
                MakeUser(t9, "standard.vizinho@singularsystem.com.br", "Prof. Vizinho", null)
            );
            db.UserRoles.AddRange(
                new IdentityUserRole<string> { UserId = t5, RoleId = "r-sa" },
                new IdentityUserRole<string> { UserId = "sub-5-active", RoleId = "r-t" },
                new IdentityUserRole<string> { UserId = "sub-5-inactive", RoleId = "r-t" }
            );

            // Tenant 1: newer Cancelled subscription + older Active subscription -> GetCurrentAsync and reader MUST both pick Active
            db.PlanSubscriptions.AddRange(
                new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = t1,
                    PlanType = PlanType.Standard,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = 5,
                    MaxUsers = 0,
                    StartDate = DateTime.UtcNow.AddDays(-30),
                    CreatedAt = DateTime.UtcNow.AddDays(-30)
                },
                new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = t1,
                    PlanType = PlanType.Golden,
                    Status = SubscriptionStatus.Cancelled,
                    QuotaDocuments = 0,
                    MaxUsers = 0,
                    StartDate = DateTime.UtcNow.AddDays(-1),
                    CreatedAt = DateTime.UtcNow.AddDays(-1)
                },
                new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = t5,
                    PlanType = PlanType.Empresa,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = 0,
                    MaxUsers = 3,
                    StartDate = DateTime.UtcNow.AddDays(-10),
                    CreatedAt = DateTime.UtcNow.AddDays(-10)
                },
                new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = t9,
                    PlanType = PlanType.Standard,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = 5,
                    MaxUsers = 0,
                    StartDate = DateTime.UtcNow.AddDays(-5),
                    CreatedAt = DateTime.UtcNow.AddDays(-5)
                }
            );

            // Clinical data that MUST NEVER appear in list or detail responses
            var studentId = Guid.NewGuid();
            db.Students.Add(new Student
            {
                ID = studentId,
                TenantId = t5,
                FullName = "ALUNO_CLINICO_SECRETO",
                CPF = "999.888.777-66",
                Address = "Rua Sigilosa 123",
                City = "São Paulo",
                State = "SP",
                NameOfPersonResponsible = "Responsável Secreto",
                DateOfBirth = new DateTime(2016, 4, 10, 0, 0, 0, DateTimeKind.Utc),
                IsActive = true
            });
            db.PEIs.Add(new PEI
            {
                ID = Guid.NewGuid(),
                StudentID = studentId,
                TenantId = t5,
                DocumentStatus = Status.InProgress
            });

            // 30 audit events for t5 -> detail must return at most 20
            for (var i = 0; i < 30; i++)
            {
                db.AdminAuditEvents.Add(new AdminAuditEvent
                {
                    Id = Guid.NewGuid(),
                    OccurredAtUtc = DateTime.UtcNow.AddMinutes(-i),
                    ActorUserId = "admin-1",
                    ActorEmail = "admin@singularsystem.com.br",
                    TenantId = t5,
                    Action = $"Action-{i:D2}",
                    Reason = $"Motivo suficientemente longo {i}",
                    CorrelationId = $"corr-{i}"
                });
            }
            await db.SaveChangesAsync();

            var profSvc = new TenantProfessionalConfigService(new TenantProfessionalConfigRepository(db));
            var auditSvc = new AdminAuditService(db);
            var reader = new PlatformTenantReader(db, profSvc, auditSvc);
            var subRepo = new PlanSubscriptionRepository(db);
            var controller = new TenantsAdminController(reader);

            // 1. Listing matches GetCurrentAsync for t1 (Active Standard, not newer Cancelled Golden)
            var listOk = Assert.IsType<OkObjectResult>(await controller.List());
            var listData = Assert.IsType<ApiResponse<TenantsPageDto>>(listOk.Value).Data;
            Assert.Equal(3, listData.Total);

            var t1Item = listData.Items.Single(x => x.TenantId == t1);
            var repoCurrentT1 = await subRepo.GetCurrentAsync(t1);
            Assert.NotNull(repoCurrentT1);
            Assert.Equal(repoCurrentT1!.PlanType, t1Item.PlanType);
            Assert.Equal(repoCurrentT1.Status, t1Item.Status);

            var listJson = JsonSerializer.Serialize(listData);
            Assert.DoesNotContain("ALUNO_CLINICO_SECRETO", listJson);
            Assert.DoesNotContain("999.888.777-66", listJson);

            // 2. Detail for 5555... lists active & inactive subordinates, has UsedStudents = 1, caps audit at 20, zero clinical data
            var detailOk = Assert.IsType<OkObjectResult>(await controller.GetDetail(t5));
            var detail = Assert.IsType<ApiResponse<TenantDetail>>(detailOk.Value).Data;
            Assert.Equal(1, detail.Current.UsedStudents);
            Assert.Equal(1, detail.Current.UserCount); // only active subordinate
            Assert.Equal(3, detail.Users.Count); // owner + active sub + inactive sub
            Assert.Contains(detail.Users, u => u.UserId == "sub-5-active" && u.IsActive);
            Assert.Contains(detail.Users, u => u.UserId == "sub-5-inactive" && !u.IsActive);
            Assert.Equal(20, detail.RecentAuditEvents.Count);
            Assert.Equal("Action-00", detail.RecentAuditEvents[0].Action);

            var detailJson = JsonSerializer.Serialize(detail);
            Assert.DoesNotContain("ALUNO_CLINICO_SECRETO", detailJson);
            Assert.DoesNotContain("999.888.777-66", detailJson);
            Assert.DoesNotContain("Responsável Secreto", detailJson);

            // 3. Validation order (page before pageSize) and 404
            var badBoth = Assert.IsType<BadRequestObjectResult>(await controller.List(page: 0, pageSize: 100));
            Assert.Equal("INVALID_PAGE", Assert.IsType<ApiResponse<object>>(badBoth.Value).ErrorCode);

            var badSize = Assert.IsType<BadRequestObjectResult>(await controller.List(page: 1, pageSize: 51));
            Assert.Equal("INVALID_PAGE_SIZE", Assert.IsType<ApiResponse<object>>(badSize.Value).ErrorCode);

            var badPlan = Assert.IsType<BadRequestObjectResult>(await controller.List(plan: "Inexistente"));
            Assert.Equal("INVALID_PLAN_FILTER", Assert.IsType<ApiResponse<object>>(badPlan.Value).ErrorCode);

            var notFound = Assert.IsType<NotFoundObjectResult>(await controller.GetDetail("tenant-inexistente"));
            Assert.Equal("TENANT_NOT_FOUND", Assert.IsType<ApiResponse<object>>(notFound.Value).ErrorCode);
        }
    }
}
