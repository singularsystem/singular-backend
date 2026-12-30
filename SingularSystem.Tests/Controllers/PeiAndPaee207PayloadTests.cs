using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Controllers;
using SingularSystem.Domain.Access;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Services;
using SingularSystem.DTOs;
using SingularSystem.DTOs.PEIs;
using SingularSystem.DTOs.Responses;
using SingularSystem.DTOs.Users;
using SingularSystem.Interfaces;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using Xunit;

namespace SingularSystem.Tests.Controllers;

public class PeiAndPaee207PayloadTests
{
    private sealed class FakeSignatureService(bool throwEx) : ISignatureService
    {
        public Task<bool> CreateDoc(Guid idDoc, string type) =>
            throwEx ? Task.FromException<bool>(new HttpRequestException("NeckSign down")) : Task.FromResult(false);
        public Task<bool> DeleteDoc(Guid idDoc, string type) => Task.FromResult(true);
        public Task<SignatureDocumentDetails?> GetDocumentDetails(string documentToken, bool bypassCooldown = false) => Task.FromResult<SignatureDocumentDetails?>(null);
        public Task<bool> SyncDocument(string documentToken, bool bypassCooldown = false) => Task.FromResult(false);
        public Task SyncPendingDocuments() => Task.CompletedTask;
    }

    private sealed class FakeUserSummaryFactory : IUserSummaryFactory
    {
        public Task<UserSummaryResponse?> CreateAsync(ApplicationUser? user) =>
            Task.FromResult<UserSummaryResponse?>(user == null ? null : new UserSummaryResponse { ID = user.Id, FullName = user.FullName });
        public Task<Dictionary<string, UserSummaryResponse>> CreateManyAsync(IEnumerable<ApplicationUser> users) =>
            Task.FromResult(users.ToDictionary(u => u.Id, u => new UserSummaryResponse { ID = u.Id, FullName = u.FullName }));
    }

    private sealed class FakeTenantContext(string tenantId) : ITenantContext
    {
        public string? TenantId => tenantId;
        public bool IsPrivatePlan => true;
        public PlanSubscription? Subscription => null;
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
    }

    private static AppDbContext CreateDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"PeiPaee207_{Guid.NewGuid():N}")
            .Options;
        return new AppDbContext(opts);
    }

    private static void AttachUser(ControllerBase controller, string userId, string tenantId = "t1")
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection()
                    .AddSingleton<ITenantContext>(new FakeTenantContext(tenantId))
                    .AddSingleton<IStudentAccessPolicy>(new StudentAccessPolicy())
                    .BuildServiceProvider(),
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, userId),
                    new Claim(ClaimTypes.Role, "Teacher")
                }, "TestAuth"))
            }
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetPEI_WhenCreateDocFailsOrThrows_Returns207WithPEIResponse(bool throwException)
    {
        await using var db = CreateDb();
        var user = new ApplicationUser { Id = "u1", UserName = "u1@test.com", FullName = "Profa Ana", TenantId = "t1" };
        var student = new Student { ID = Guid.NewGuid(), FullName = "João", City = "São Paulo", State = "SP", TenantId = "t1", IsActive = true };
        var pei = new PEI
        {
            ID = Guid.NewGuid(),
            StudentID = student.ID,
            Student = student,
            UserID = user.Id,
            User = user,
            Serie = Serie.FirstYear,
            SchoolYear = 2026,
            SignUrl = "",
            TenantId = "t1"
        };
        db.Users.Add(user);
        db.Students.Add(student);
        db.PEIs.Add(pei);
        await db.SaveChangesAsync();

        var controller = new PEIsController(
            NullLogger<PEIsController>.Instance,
            db,
            null!,
            new FakeUserSummaryFactory(),
            new FakeSignatureService(throwException),
            new FakeUserManager(user, new List<string> { "Teacher" }),
            new FakeTenantContext("t1"));
        AttachUser(controller, user.Id, "t1");

        var result = await controller.GetPEI(pei.ID);
        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(207, obj.StatusCode);

        var api = Assert.IsType<ApiResponse<PEIResponse?>>(obj.Value);
        Assert.True(api.Success);
        Assert.NotNull(api.Data);
        Assert.Equal(pei.ID, api.Data!.ID);
        Assert.NotNull(api.Data.Professional);
        Assert.NotNull(api.Data.Student);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetPAEE_WhenCreateDocFailsOrThrows_Returns207WithPAEEResponse(bool throwException)
    {
        await using var db = CreateDb();
        var user = new ApplicationUser { Id = "u2", UserName = "u2@test.com", FullName = "Profa Bia", TenantId = "t2" };
        var student = new Student { ID = Guid.NewGuid(), FullName = "Maria", City = "São Paulo", State = "SP", TenantId = "t2", IsActive = true };
        var portage = new PortageGuide { ID = Guid.NewGuid(), StudentID = student.ID, UserID = user.Id, PortageAgeRange = AgeRange.SevenOrMore, TenantId = "t2" };
        var paee = new PAEE
        {
            ID = Guid.NewGuid(),
            StudentID = student.ID,
            Student = student,
            UserID = user.Id,
            User = user,
            PortageID = portage.ID,
            Portage = portage,
            AcademicRecord = "",
            MedicalReport = "",
            Medications = "",
            FollowUp = "",
            CompositionOfAssisting = "",
            AdditionalObservations = "",
            SignUrl = "",
            TenantId = "t2"
        };
        db.Users.Add(user);
        db.Students.Add(student);
        db.PortageGuides.Add(portage);
        db.PAEEs.Add(paee);
        await db.SaveChangesAsync();

        var controller = new PAEEsController(
            db,
            NullLogger<PAEEsController>.Instance,
            null!,
            new FakeUserManager(user, new List<string> { "Teacher" }),
            new FakeSignatureService(throwException),
            new FakeUserSummaryFactory(),
            new FakeTenantContext("t2"));
        AttachUser(controller, user.Id, "t2");

        var result = await controller.GetPAEE(paee.ID);
        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(207, obj.StatusCode);

        var api = Assert.IsType<ApiResponse<PAEEResponse>>(obj.Value);
        Assert.True(api.Success);
        Assert.NotNull(api.Data);
        Assert.Equal(paee.ID, api.Data!.ID);
        Assert.NotNull(api.Data.Professional);
        Assert.NotNull(api.Data.Student);
    }
}
