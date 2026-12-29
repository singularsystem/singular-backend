using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Controllers;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Statistics;
using SingularSystem.Domain.Tenancy;
using SingularSystem.DTOs.Statistics;
using SingularSystem.DTOs.Students;
using SingularSystem.Extensions;
using SingularSystem.Mappers;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using Xunit;

namespace SingularSystem.Tests.Students;

public class StudentDisabilitiesAndStatisticsTests
{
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

    private sealed class FakeTenantContext(string tenantId) : ITenantContext
    {
        public string? TenantId => tenantId;
        public bool IsPrivatePlan => true;
        public PlanSubscription? Subscription => null;
    }

    private sealed class FakeDashboardPolicy : IDashboardStatisticsPolicy
    {
        public DashboardFieldAccess Resolve(ITenantContext? tenant) =>
            new(IncludeReportFields: false, IncludeGeographicFields: false, RestrictToTenantAreas: true);
    }

    private sealed class FakeTenantReader : IDashboardTenantReader
    {
        public Task<IReadOnlyDictionary<ProfessionalArea, int>> GetActiveAreaCountsAsync(string tenantId, string? sex) =>
            Task.FromResult<IReadOnlyDictionary<ProfessionalArea, int>>(new Dictionary<ProfessionalArea, int>());
        public Task<string?> GetOwnerFullNameAsync(string tenantId) => Task.FromResult<string?>("Owner");
    }

    private static AppDbContext CreateDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"StudentDis_{Guid.NewGuid():N}")
            .Options;
        return new AppDbContext(opts);
    }

    [Fact]
    public void StudentMapper_ToEntity_SetsAEEAndPersistsDisabilitiesAndDisorders()
    {
        var req = new StudentRequest
        {
            FullName = "Aluno Teste",
            Sex = "Masculino",
            DateOfBirth = new DateTime(2015, 5, 10),
            Address = "Rua A, 10",
            Serie = "1º Ano",
            NameOfPersonResponsible = "Mãe Teste",
            MaritalStatusParents = "Solteiro",
            SkinColor = "Pardo",
            TypeOfDisability = new List<string>
            {
                TypeOfDisability.TEA.GetDisplayName(),
                TypeOfDisability.Physical.GetDisplayName(),
            },
            TypeOfDisorder = new List<string>
            {
                TypeOfDisorder.ADHD.GetDisplayName(),
            }
        };

        var entity = StudentMapper.ToEntity(req, null);
        Assert.Equal("AEE", entity.RegistrationType);
        Assert.Equal(2, entity.Disabilities.Count);
        Assert.Single(entity.Disorders);

        var resp = StudentMapper.ToResponse(entity);
        Assert.Equal("AEE", resp.RegistrationType);
        Assert.Equal(TypeOfDisability.Multiple.GetDisplayName(), resp.TypeOfDisability);
        Assert.Equal(2, resp.Disabilities.Count);
        Assert.Single(resp.Disorders);
    }

    [Fact]
    public void StudentMapper_ToEntity_WithoutDisabilities_SetsGeral()
    {
        var req = new StudentRequest
        {
            FullName = "Aluno Geral",
            Sex = "Feminino",
            DateOfBirth = new DateTime(2016, 1, 1),
            Address = "Rua B, 20",
            Serie = "2º Ano",
            NameOfPersonResponsible = "Pai Teste",
            MaritalStatusParents = "Casado",
            SkinColor = "Branco",
        };

        var entity = StudentMapper.ToEntity(req, null);
        Assert.Equal("Geral", entity.RegistrationType);
        Assert.Empty(entity.Disabilities);
        Assert.Empty(entity.Disorders);
    }

    [Fact]
    public async Task StatisticsController_GetDashboardSummary_CountsDeclaredTeaAndMultipleOnPrivatePlan()
    {
        await using var db = CreateDb();
        var user = new ApplicationUser { Id = "u-priv", UserName = "p@test.com", FullName = "Profa", TenantId = "tenant-priv" };
        db.Users.Add(user);

        var sTea = new Student
        {
            ID = Guid.NewGuid(),
            FullName = "Aluno TEA",
            City = "São Paulo",
            State = "SP",
            DateOfBirth = new DateTime(2016, 3, 1),
            TenantId = "tenant-priv",
            RegistrationType = "AEE",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            Disabilities = new List<Student_TypeOfDisability>
            {
                new() { Disability = TypeOfDisability.TEA }
            }
        };
        var sMulti = new Student
        {
            ID = Guid.NewGuid(),
            FullName = "Aluno Multi",
            City = "São Paulo",
            State = "SP",
            DateOfBirth = new DateTime(2015, 7, 1),
            TenantId = "tenant-priv",
            RegistrationType = "AEE",
            IsActive = true,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            Disabilities = new List<Student_TypeOfDisability>
            {
                new() { Disability = TypeOfDisability.Physical },
                new() { Disability = TypeOfDisability.Deafness }
            }
        };
        db.Students.AddRange(sTea, sMulti);
        await db.SaveChangesAsync();

        var controller = new StatisticsController(
            db,
            NullLogger<StatisticsController>.Instance,
            new FakeUserManager(user, new List<string> { "Teacher" }),
            new FakeTenantContext("tenant-priv"),
            new FakeDashboardPolicy(),
            new FakeTenantReader());

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, user.Id),
                    new Claim(ClaimTypes.Role, "Teacher")
                }, "TestAuth"))
            }
        };

        var result = await controller.GetDashboardSummary(new DashboardFilter());
        var ok = Assert.IsType<OkObjectResult>(result);
        var propData = ok.Value!.GetType().GetProperty("Data")?.GetValue(ok.Value);
        Assert.NotNull(propData);

        var typeOfDisability = propData!.GetType().GetProperty("TypeOfDisability")?.GetValue(propData)
            as Dictionary<string, int>;
        Assert.NotNull(typeOfDisability);
        Assert.Equal(1, typeOfDisability![TypeOfDisability.TEA.GetDisplayName()]);
        Assert.Equal(1, typeOfDisability[TypeOfDisability.Multiple.GetDisplayName()]);
    }
}
