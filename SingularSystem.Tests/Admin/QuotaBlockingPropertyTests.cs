using System;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Models.Entities;

namespace SingularSystem.Tests.Admin
{
    public sealed class QuotaBlockingPropertyTests
    {
        // Feature: modulo-5-painel-admin-plataforma, Property 6: Cota abaixo do uso conclui com aviso e nunca remove alunos
        // Validates: Requirements 6.6, 6.10, 7.8
        [Property(MaxTest = 100)]
        public Property Quota_and_user_limit_below_usage_complete_with_warning_and_never_remove_students_or_users(
            PositiveInt usedStudentsSeed,
            PositiveInt newQuotaSeed,
            PositiveInt usedUsersSeed,
            PositiveInt newMaxUsersSeed,
            bool testChangePlan)
        {
            using var fx = new AdminServiceTestFixture();

            var usedStudents = usedStudentsSeed.Get % 8; // 0..7
            var newQuota = newQuotaSeed.Get % 8;         // 0 (unlimited) .. 7
            var usedUsers = usedUsersSeed.Get % 6;       // 0..5
            var newMaxUsers = newMaxUsersSeed.Get % 6;   // 0 (unlimited) .. 5

            var admin = fx.CreateUser("admin-q", "admin@singularsystem.com.br", "Admin", null);
            var tenantId = "tenant-q-1";
            var owner = fx.CreateUser(tenantId, "owner@q.com", "Owner", tenantId);
            fx.EnsureRoleAndAssign(owner, "SchoolAdmin");

            for (var i = 0; i < usedUsers; i++)
            {
                var subU = fx.CreateUser($"sub-q-{i}", $"subq{i}@q.com", $"Sub {i}", tenantId);
                fx.EnsureRoleAndAssign(subU, "Teacher");
            }

            for (var i = 0; i < usedStudents; i++)
            {
                fx.Db.Students.Add(new Student
                {
                    ID = Guid.NewGuid(),
                    TenantId = tenantId,
                    FullName = $"Aluno {i}",
                    Address = "Rua A",
                    City = "São Paulo",
                    State = "SP",
                    NameOfPersonResponsible = "Resp",
                    DateOfBirth = new DateTime(2015, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    IsActive = true
                });
            }

            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = tenantId,
                PlanType = PlanType.Empresa,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 0,
                MaxUsers = 5,
                StartDate = DateTime.UtcNow.AddDays(-10),
                CreatedAt = DateTime.UtcNow.AddDays(-10)
            };
            fx.Db.PlanSubscriptions.Add(sub);
            fx.Db.SaveChanges();

            AdminOperationResult res;
            if (testChangePlan)
            {
                res = fx.Service.ChangePlanAsync(
                    tenantId,
                    new ChangePlanRequest(PlanType.Standard, newQuota, newMaxUsers, "Troca de plano para validar cota abaixo do uso.", sub.ConcurrencyStamp),
                    admin.Id,
                    "corr-1").GetAwaiter().GetResult();
            }
            else
            {
                res = fx.Service.ChangeQuotaAsync(
                    tenantId,
                    new ChangeQuotaRequest(newQuota, newMaxUsers, "Alteração de cota para validar aviso não bloqueante.", sub.ConcurrencyStamp),
                    admin.Id,
                    "corr-1").GetAwaiter().GetResult();
            }

            var expectedQuotaExceeded = newQuota > 0 && newQuota < usedStudents;
            var expectedUsersExceeded = newMaxUsers > 0 && newMaxUsers < usedUsers;

            var activeStudentsAfter = fx.Db.Students.AsNoTracking().Count(s => s.IsActive && s.TenantId == tenantId);
            var activeSubsAfter = fx.Db.Users.IgnoreQueryFilters().AsNoTracking().Count(u => u.IsActive && u.TenantId == tenantId && u.Id != tenantId);

            var ok = res.Tenant.QuotaDocuments == newQuota &&
                     res.Tenant.MaxUsers == newMaxUsers &&
                     res.QuotaExceeded == expectedQuotaExceeded &&
                     res.UsersExceeded == expectedUsersExceeded &&
                     activeStudentsAfter == usedStudents &&
                     activeSubsAfter == usedUsers;

            return ok.ToProperty()
                .Label($"usedS={usedStudents}, newQ={newQuota}, qExc={res.QuotaExceeded}, usedU={usedUsers}, newU={newMaxUsers}, uExc={res.UsersExceeded}");
        }
    }
}
