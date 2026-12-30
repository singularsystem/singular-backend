using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Controllers;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Statistics;
using SingularSystem.Domain.Tenancy;
using SingularSystem.DTOs;
using SingularSystem.DTOs.RegularTeachers.NeuropsychopedagogicalQuestionnaires;
using SingularSystem.DTOs.Statistics;
using SingularSystem.Interfaces;
using SingularSystem.Mappers;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Security
{
    public sealed class Stage1MultiTenantIsolationTests
    {
        private sealed class FakeTenantContext : ITenantContext
        {
            public string? TenantId { get; init; }
            public bool IsPrivatePlan { get; init; }
            public PlanSubscription? Subscription { get; init; }
        }

        private sealed class NoOpSignatureService : ISignatureService
        {
            public int GetDocumentDetailsCallCount { get; private set; }
            public Task<bool> CreateDoc(Guid idDoc, string type) => Task.FromResult(true);
            public Task<bool> DeleteDoc(Guid idDoc, string type) => Task.FromResult(true);
            public Task<SignatureDocumentDetails?> GetDocumentDetails(string documentToken, bool bypassCooldown = false)
            {
                GetDocumentDetailsCallCount++;
                return Task.FromResult<SignatureDocumentDetails?>(null);
            }
            public Task<bool> SyncDocument(string documentToken, bool bypassCooldown = false) => Task.FromResult(true);
            public Task SyncPendingDocuments() => Task.CompletedTask;
        }

        private sealed class NoOpSignedMediaResolver : ISignedMediaResolver
        {
            public bool IsZapSignUrl(string? signedFile) => false;
            public bool IsOwnS3Reference(string? signedFile) => false;
            public string GeneratePreSignedUrl(string s3ObjectKey, double durationMinutes = 60) => string.Empty;
        }

        private sealed class FakeUserStore : IUserStore<ApplicationUser>
        {
            public void Dispose() { }
            public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Id);
            public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.UserName);
            public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken ct) => Task.CompletedTask;
            public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.NormalizedUserName);
            public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken ct) => Task.CompletedTask;
            public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(IdentityResult.Success);
            public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(IdentityResult.Success);
            public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(IdentityResult.Success);
            public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken ct) => Task.FromResult<ApplicationUser?>(null);
            public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken ct) => Task.FromResult<ApplicationUser?>(null);
        }

        private sealed class FakeUserManager(ApplicationUser user, IList<string> roles)
            : UserManager<ApplicationUser>(new FakeUserStore(), null!, null!, null!, null!, null!, null!, null!, null!)
        {
            public override Task<ApplicationUser?> FindByIdAsync(string userId) =>
                Task.FromResult<ApplicationUser?>(userId == user.Id ? user : null);
            public override Task<IList<string>> GetRolesAsync(ApplicationUser u) =>
                Task.FromResult(roles);
            public override Task<IList<ApplicationUser>> GetUsersInRoleAsync(string roleName) =>
                Task.FromResult<IList<ApplicationUser>>(new List<ApplicationUser>());
        }

        private sealed class FullDashboardPolicy : IDashboardStatisticsPolicy
        {
            public DashboardFieldAccess Resolve(ITenantContext? tenant) => DashboardFieldAccess.Full;
        }

        private sealed class NullTenantReader : IDashboardTenantReader
        {
            public Task<IReadOnlyDictionary<ProfessionalArea, int>> GetActiveAreaCountsAsync(string tenantId, string? sex) =>
                Task.FromResult<IReadOnlyDictionary<ProfessionalArea, int>>(new Dictionary<ProfessionalArea, int>());
            public Task<string?> GetOwnerFullNameAsync(string tenantId) => Task.FromResult<string?>(null);
        }

        private static AppDbContext CreateDb() =>
            new(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"stage1-{Guid.NewGuid():N}")
                .Options);

        [Theory]
        [InlineData(null, "PI", false)]
        [InlineData("", "PI", false)]
        [InlineData("   ", "PI", false)]
        [InlineData("PI", null, false)]
        [InlineData("PI", "", false)]
        [InlineData(null, null, false)]
        [InlineData("PI", "Piauí", true)]
        public void Helpers_StateMatches_FailsClosedOnNullOrWhitespace(string? a, string? b, bool expected)
        {
            Assert.Equal(expected, Helpers.StateMatches(a, b));
        }

        [Theory]
        [InlineData(null, "Piripiri", false)]
        [InlineData("", "Piripiri", false)]
        [InlineData("Piripiri", "", false)]
        [InlineData("   ", "   ", false)]
        [InlineData("Piripiri", "piripiri", true)]
        public void Helpers_CityMatches_FailsClosedOnNullOrWhitespace(string? a, string? b, bool expected)
        {
            Assert.Equal(expected, Helpers.CityMatches(a, b));
        }

        [Fact]
        public void StudentAccessPolicy_DeniesPublicUserFromAccessingPrivateTenantStudent()
        {
            var policy = new StudentAccessPolicy();
            var user = new ApplicationUser { Id = "u-pub", State = "PI", City = "Piripiri" };
            var privateStudent = new Student
            {
                ID = Guid.NewGuid(),
                State = "PI",
                City = "Piripiri",
                TenantId = "tenant-empresa-1"
            };
            var publicTenant = new FakeTenantContext { IsPrivatePlan = false };

            Assert.False(policy.CanAccess(user, privateStudent, new[] { "Secretary" }, publicTenant));
            Assert.False(policy.CanAccess(user, privateStudent, new[] { "Psychologist" }, publicTenant));
            Assert.True(policy.CanAccess(user, privateStudent, new[] { "Admin" }, publicTenant));
        }

        [Fact]
        public void TenantListingExtensions_IsolatesPrivateAndPublicStudents()
        {
            var sPub = new Student { ID = Guid.NewGuid(), FullName = "Pub", TenantId = null };
            var sPubEmpty = new Student { ID = Guid.NewGuid(), FullName = "PubEmpty", TenantId = "" };
            var sPrivA = new Student { ID = Guid.NewGuid(), FullName = "PrivA", TenantId = "t-a" };
            var sPrivB = new Student { ID = Guid.NewGuid(), FullName = "PrivB", TenantId = "t-b" };
            var all = new[] { sPub, sPubEmpty, sPrivA, sPrivB }.AsQueryable();

            var publicCtx = new FakeTenantContext { IsPrivatePlan = false };
            var privateACtx = new FakeTenantContext { IsPrivatePlan = true, TenantId = "t-a" };

            var publicNonAdmin = all.WhereInTenant(publicCtx, isAdmin: false).ToList();
            Assert.Equal(2, publicNonAdmin.Count);
            Assert.DoesNotContain(publicNonAdmin, s => s.TenantId == "t-a" || s.TenantId == "t-b");

            var publicAdmin = all.WhereInTenant(publicCtx, isAdmin: true).ToList();
            Assert.Equal(4, publicAdmin.Count);

            var privateA = all.WhereInTenant(privateACtx, isAdmin: false).ToList();
            Assert.Single(privateA);
            Assert.Equal("t-a", privateA[0].TenantId);
        }

        [Fact]
        public void DocumentImmutabilityPolicy_ProtectsSignedOrCompleteDocuments()
        {
            var policy = DocumentImmutabilityPolicy.Default;

            Assert.False(policy.IsImmutable(new Report { DocumentStatus = Status.InProgress }));
            Assert.True(policy.IsImmutable(new Report { DocumentStatus = Status.Complete }));
            Assert.True(policy.IsImmutable(new Report { SignatureBlocked = true }));
            Assert.True(policy.IsImmutable(new Report { PsychologistSign = true }));
            Assert.True(policy.IsImmutable(new Report { SocialWorkerSignedAt = DateTime.UtcNow }));

            Assert.False(policy.IsImmutable(new PEI { DocumentStatus = Status.InProgress }));
            Assert.True(policy.IsImmutable(new PEI { TeacherSign = true }));

            Assert.False(policy.IsImmutable(new PAEE { DocumentStatus = Status.InProgress }));
            Assert.True(policy.IsImmutable(new PAEE { SignedAt = DateTime.UtcNow }));

            Assert.False(policy.IsImmutable(new RegularTeacherEvaluationDocument { DocumentStatus = Status.InProgress }));
            Assert.True(policy.IsImmutable(new RegularTeacherEvaluationDocument { DocumentStatus = Status.Complete }));
        }

        [Fact]
        public void RegularTeacherQuestionnaireMapper_IgnoresSpoofedUserIdFromPayload()
        {
            var authenticatedUserId = Guid.NewGuid().ToString();
            var spoofedUserId = Guid.NewGuid();
            var request = new RegularTeacherQuestionnaireRequest
            {
                StudentID = Guid.NewGuid(),
                UserID = spoofedUserId,
                BehaviorTraits = new(),
                DevelopmentLevel = StudentDevelopmentComparison.Average.ToString()
            };

            var entity = RegularTeacherQuestionnaireMapper.ToEntity(request, authenticatedUserId);

            Assert.Equal(authenticatedUserId, entity.UserID);
            Assert.NotEqual(spoofedUserId.ToString(), entity.UserID);
        }

        [Fact]
        public async Task StudentEvaluationDocumentService_BlocksResetOnImmutableDocument()
        {
            await using var db = CreateDb();
            var questionnaireId = Guid.NewGuid();
            db.RegularTeacherEvaluationDocuments.Add(new RegularTeacherEvaluationDocument
            {
                ID = Guid.NewGuid(),
                RegularTeacherQuestionnaireID = questionnaireId,
                DocumentStatus = Status.Complete,
                TeacherSign = true
            });
            await db.SaveChangesAsync();

            var service = new StudentEvaluationDocumentService(db, new FakeTenantContext { IsPrivatePlan = false });

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.MarkAsOutdatedByQuestionnaireAsync(questionnaireId));
        }

        [Theory]
        [InlineData("short")]
        [InlineData("../etc/passwd")]
        [InlineData("token with spaces")]
        [InlineData("bad$token!value")]
        public async Task DocumentsSignatureController_RejectsInvalidTokenFormatWith400(string invalidToken)
        {
            await using var db = CreateDb();
            var sig = new NoOpSignatureService();
            var controller = new DocumentsSignatureController(
                sig,
                new NoOpSignedMediaResolver(),
                db,
                NullLogger<DocumentsSignatureController>.Instance);

            var result = await controller.GetSignedUrl(invalidToken);

            Assert.IsType<BadRequestObjectResult>(result);
            Assert.Equal(0, sig.GetDocumentDetailsCallCount);
        }

        [Fact]
        public async Task DocumentsSignatureController_UnknownToken_FailsClosedWith404WithoutCallingProvider()
        {
            await using var db = CreateDb();
            var sig = new NoOpSignatureService();
            var controller = new DocumentsSignatureController(
                sig,
                new NoOpSignedMediaResolver(),
                db,
                NullLogger<DocumentsSignatureController>.Instance);

            var result = await controller.GetSignedUrl("valid-unknown-token-12345");

            Assert.IsType<NotFoundObjectResult>(result);
            Assert.Equal(0, sig.GetDocumentDetailsCallCount);
        }

        [Fact]
        public async Task StatisticsController_GetDashboardSummary_IsStrictlyReadOnly()
        {
            await using var db = CreateDb();
            var admin = new ApplicationUser
            {
                Id = "adm-1",
                UserName = "adm@test.com",
                FullName = "Admin",
                State = "PI",
                City = "Piripiri"
            };
            var student = new Student
            {
                ID = Guid.NewGuid(),
                FullName = "Aluno RO",
                City = "Piripiri",
                State = "PI",
                DateOfBirth = new DateTime(2016, 1, 1),
                RegistrationType = "Geral",
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                Disabilities = new List<Student_TypeOfDisability>
                {
                    new() { Disability = TypeOfDisability.TEA }
                }
            };
            db.Students.Add(student);
            await db.SaveChangesAsync();

            var controller = new StatisticsController(
                db,
                NullLogger<StatisticsController>.Instance,
                new FakeUserManager(admin, new List<string> { "Admin" }),
                new FakeTenantContext { IsPrivatePlan = false },
                new FullDashboardPolicy(),
                new NullTenantReader());
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, admin.Id),
                        new Claim(ClaimTypes.Role, "Admin")
                    }, "TestAuth"))
                }
            };

            var result = await controller.GetDashboardSummary(new DashboardFilter());
            Assert.IsType<OkObjectResult>(result);

            var persisted = await db.Students.AsNoTracking().SingleAsync(s => s.ID == student.ID);
            Assert.Equal("Geral", persisted.RegistrationType);
        }
    }
}
