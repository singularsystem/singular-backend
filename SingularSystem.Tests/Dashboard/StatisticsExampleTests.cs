using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Authorization;
using SingularSystem.Controllers;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Domain.Tenancy;
using SingularSystem.DTOs.Statistics;
using SingularSystem.Infrastructure.Plans;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Dashboard
{
    public sealed class StatisticsExampleTests
    {
        private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

        [Theory]
        [InlineData(PlanType.Standard)]
        [InlineData(PlanType.Golden)]
        public async Task Standard_And_Golden_Do_Not_Call_GetUsersInRoleAsync_And_Omit_Reports(PlanType planType)
        {
            var (db, userManager) = await DashboardTestHelpers.CreateInMemoryIdentityAsync($"ex-std-{Guid.NewGuid()}");
            var tenantId = "tenant-owner-1";
            var owner = new ApplicationUser { Id = tenantId, UserName = "owner@t.com", Email = "owner@t.com", FullName = "Titular Privado", IsActive = true };
            await userManager.CreateAsync(owner);
            await userManager.AddToRoleAsync(owner, "Teacher");

            var student = new Student { ID = Guid.NewGuid(), FullName = "Aluno", Sex = Sex.Female, DateOfBirth = new DateTime(2015, 1, 1), State = "PI", City = "Piripiri", Address = "Rua 1", NameOfPersonResponsible = "Resp", TenantId = tenantId, IsActive = true };
            db.Students.Add(student);
            db.Reports.Add(new Report { ID = Guid.NewGuid(), StudentID = student.ID, Student = student, ReportStatus = Status.Complete, DocumentStatus = Status.Complete });
            await db.SaveChangesAsync();

            userManager.ResetSpy();
            var ctrl = DashboardTestHelpers.CreateStatisticsController(db, userManager, DashboardTestHelpers.MakePrivateTenant(tenantId, planType), tenantId);

            var ok = Assert.IsType<OkObjectResult>(await ctrl.GetDashboardSummary(new DashboardFilter()));
            var dto = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(ok.Value).Data!;

            Assert.Equal(0, userManager.GetUsersInRoleCallCount);
            Assert.Null(dto.Reports);
            Assert.Null(dto.TotalReports);
            Assert.Null(dto.NumberOfProfessionalsPerArea);
            Assert.Equal("Titular Privado", dto.TenantOwnerName);
        }

        [Fact]
        public async Task Empresa_Default_Config_Omits_SocialWork_From_Professionals_And_SocialWorker_Fields_From_Json()
        {
            var (db, userManager) = await DashboardTestHelpers.CreateInMemoryIdentityAsync($"ex-emp-{Guid.NewGuid()}");
            var tenantId = "tenant-emp-1";
            var owner = new ApplicationUser { Id = tenantId, UserName = "emp@t.com", Email = "emp@t.com", FullName = "Diretoria Colégio Vanguarda", IsActive = true };
            await userManager.CreateAsync(owner);
            await userManager.AddToRoleAsync(owner, "SchoolAdmin");

            var ctrl = DashboardTestHelpers.CreateStatisticsController(db, userManager, DashboardTestHelpers.MakePrivateTenant(tenantId, PlanType.Empresa), tenantId);
            var ok = Assert.IsType<OkObjectResult>(await ctrl.GetDashboardSummary(new DashboardFilter()));
            var dto = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(ok.Value).Data!;
            var json = JsonNode.Parse(JsonSerializer.Serialize(dto, WebJsonOptions))!.AsObject();

            Assert.NotNull(dto.NumberOfProfessionalsPerArea);
            Assert.True(dto.NumberOfProfessionalsPerArea!.ContainsKey("Psicólogo(a)"));
            Assert.True(dto.NumberOfProfessionalsPerArea.ContainsKey("Psicopedagogo(a)"));
            Assert.False(dto.NumberOfProfessionalsPerArea.ContainsKey("Assistente Social"));

            Assert.False(json.ContainsKey("socialWorkerFinished"));
            Assert.False(json.ContainsKey("socialWorkerInProgress"));
            Assert.False(json.ContainsKey("socialWorkerSigned"));
            Assert.Equal("Diretoria Colégio Vanguarda", dto.TenantOwnerName);
        }

        [Fact]
        public async Task PrivatePlan_Without_Subscription_Fails_Closed_Without_Restricted_Fields()
        {
            var (db, userManager) = await DashboardTestHelpers.CreateInMemoryIdentityAsync($"ex-nosub-{Guid.NewGuid()}");
            var tenantId = "tenant-nosub";
            var owner = new ApplicationUser { Id = tenantId, UserName = "nosub@t.com", Email = "nosub@t.com", FullName = "Sem Sub", IsActive = true };
            await userManager.CreateAsync(owner);

            var brokenTenant = new FakeTenantContext { TenantId = tenantId, IsPrivatePlan = true, Subscription = null };
            var ctrl = DashboardTestHelpers.CreateStatisticsController(db, userManager, brokenTenant, tenantId);

            var ok = Assert.IsType<OkObjectResult>(await ctrl.GetDashboardSummary(new DashboardFilter()));
            var dto = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(ok.Value).Data!;

            Assert.Null(dto.TotalReports);
            Assert.Null(dto.TotalSchools);
            Assert.Null(dto.Reports);
            Assert.Null(dto.NumberOfStudentsPerSchool);
            Assert.Null(dto.NumberOfProfessionalsPerArea);
        }

        [Fact]
        public async Task Publico_And_Admin_Omit_TenantOwnerName_From_Json()
        {
            var (db, userManager) = await DashboardTestHelpers.CreateInMemoryIdentityAsync($"ex-pub-{Guid.NewGuid()}");
            var pub = new ApplicationUser { Id = "pub-1", UserName = "pub@t.com", Email = "pub@t.com", FullName = "Pub", State = "PI", City = "Piripiri", IsActive = true };
            await userManager.CreateAsync(pub);
            await userManager.AddToRoleAsync(pub, "Secretary");

            var ctrl = DashboardTestHelpers.CreateStatisticsController(db, userManager, DashboardTestHelpers.MakePublicTenant(), pub.Id);
            var ok = Assert.IsType<OkObjectResult>(await ctrl.GetDashboardSummary(new DashboardFilter()));
            var dto = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(ok.Value).Data!;
            var json = JsonNode.Parse(JsonSerializer.Serialize(dto, WebJsonOptions))!.AsObject();

            Assert.Null(dto.TenantOwnerName);
            Assert.False(json.ContainsKey("tenantOwnerName"));
        }

        [Theory]
        [InlineData(PlanType.Standard)]
        [InlineData(PlanType.Golden)]
        [InlineData(PlanType.Empresa)]
        public async Task Post_MunicipalityTotal_Returns_403_For_Private_Plans(PlanType planType)
        {
            var (db, userManager) = await DashboardTestHelpers.CreateInMemoryIdentityAsync($"ex-403-{Guid.NewGuid()}");
            var tenantId = "tenant-403";

            var services = new ServiceCollection();
            services.AddSingleton<ITenantContext>(DashboardTestHelpers.MakePrivateTenant(tenantId, planType));
            services.AddScoped<IPlanSubscriptionRepository>(_ => new PlanSubscriptionRepository(db));
            services.AddScoped<IPlanService>(sp => new PlanService(sp.GetRequiredService<IPlanSubscriptionRepository>(), db));
            var sp = services.BuildServiceProvider();

            var method = typeof(StatisticsController).GetMethod(nameof(StatisticsController.UpsertMunicipalityTotal))!;
            var attr = method.GetCustomAttributes(typeof(PlanFeatureAuthorizeAttribute), false).Cast<PlanFeatureAuthorizeAttribute>().Single();

            var httpContext = new DefaultHttpContext { RequestServices = sp };
            httpContext.Request.Method = "POST";

            var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
            var executingContext = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());

            bool nextCalled = false;
            await attr.OnActionExecutionAsync(executingContext, () =>
            {
                nextCalled = true;
                return Task.FromResult(new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), new object()));
            });

            Assert.False(nextCalled);
            var objResult = Assert.IsType<ObjectResult>(executingContext.Result);
            Assert.Equal(403, objResult.StatusCode);
            var body = Assert.IsType<ApiResponse<object>>(objResult.Value);
            Assert.Equal(PlanErrorCodes.FeatureUnavailable, body.ErrorCode);
        }

        [Fact]
        public async Task Post_MunicipalityTotal_Allows_Publico_And_Admin()
        {
            var (db, userManager) = await DashboardTestHelpers.CreateInMemoryIdentityAsync($"ex-200-{Guid.NewGuid()}");
            var admin = new ApplicationUser { Id = "adm-1", UserName = "adm@t.com", Email = "adm@t.com", FullName = "Admin", State = "PI", City = "Piripiri", IsActive = true };
            await userManager.CreateAsync(admin);
            await userManager.AddToRoleAsync(admin, "Admin");

            var services = new ServiceCollection();
            services.AddSingleton<ITenantContext>(DashboardTestHelpers.MakePublicTenant());
            services.AddScoped<IPlanSubscriptionRepository>(_ => new PlanSubscriptionRepository(db));
            services.AddScoped<IPlanService>(sp => new PlanService(sp.GetRequiredService<IPlanSubscriptionRepository>(), db));
            var sp = services.BuildServiceProvider();

            var method = typeof(StatisticsController).GetMethod(nameof(StatisticsController.UpsertMunicipalityTotal))!;
            var attr = method.GetCustomAttributes(typeof(PlanFeatureAuthorizeAttribute), false).Cast<PlanFeatureAuthorizeAttribute>().Single();

            var httpContext = new DefaultHttpContext { RequestServices = sp };
            httpContext.Request.Method = "POST";
            var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
            var executingContext = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());

            bool nextCalled = false;
            await attr.OnActionExecutionAsync(executingContext, () =>
            {
                nextCalled = true;
                return Task.FromResult(new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), new object()));
            });

            Assert.True(nextCalled);
            Assert.Null(executingContext.Result);

            var ctrl = DashboardTestHelpers.CreateStatisticsController(db, userManager, DashboardTestHelpers.MakePublicTenant(), admin.Id);
            var result = Assert.IsType<OkObjectResult>(await ctrl.UpsertMunicipalityTotal(new MunicipalityStudentTargetRequest
            {
                State = "PI",
                City = "Piripiri",
                TotalStudents = 150
            }));
            var apiResp = Assert.IsType<ApiResponse<object>>(result.Value);
            Assert.True(apiResp.Success);
        }
    }
}
