using System;
using System.Text.Json;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Mvc;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.DTOs.Statistics;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using Xunit;

namespace SingularSystem.Tests.Dashboard
{
    public sealed class StatisticsGeoFilterIgnoredPropertyTests
    {
        private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

        // Feature: modulo-3-3b-dashboard-por-plano, Property 14: Filtros geográficos de plano privado são ignorados e não vazam
        // Validates: Requirements 9.1, 9.2, 9.3, 9.5, 8.4
        [Property(MaxTest = 100)]
        public Property Private_Plan_Ignores_Geographic_Filters_And_Never_Leaks(
            byte planChoice,
            NonEmptyString randomState,
            NonEmptyString randomCity,
            byte schoolChoice)
        {
            var plan = (planChoice % 3) switch
            {
                0 => PlanType.Standard,
                1 => PlanType.Golden,
                _ => PlanType.Empresa
            };

            return VerifyAsync(plan, randomState.Get, randomCity.Get, schoolChoice).GetAwaiter().GetResult().ToProperty();
        }

        private static async Task<bool> VerifyAsync(PlanType plan, string freeState, string freeCity, byte schoolChoice)
        {
            var (db, userManager) = await DashboardTestHelpers.CreateInMemoryIdentityAsync($"p14-{Guid.NewGuid()}");

            var tenantA = "tenant-a";
            var tenantB = "tenant-b";
            var ownerA = new ApplicationUser { Id = tenantA, UserName = "a@t.com", Email = "a@t.com", FullName = "Owner A", IsActive = true };
            var ownerB = new ApplicationUser { Id = tenantB, UserName = "b@t.com", Email = "b@t.com", FullName = "Owner B", IsActive = true };
            await userManager.CreateAsync(ownerA);
            await userManager.CreateAsync(ownerB);

            var schoolB = new School { ID = Guid.NewGuid(), Name = "Escola B", State = "SP", City = "Campinas", IsActive = true };
            db.Schools.Add(schoolB);

            var created = new DateTime(2025, 5, 10, 10, 0, 0, DateTimeKind.Utc);
            var sA = new Student { ID = Guid.NewGuid(), FullName = "Aluno A", Sex = Sex.Female, DateOfBirth = new DateTime(2015, 1, 1), State = "PI", City = "Piripiri", Address = "Rua A", NameOfPersonResponsible = "RA", TenantId = tenantA, CreatedAt = created, IsActive = true };
            var sB = new Student { ID = Guid.NewGuid(), FullName = "Aluno B", Sex = Sex.Male, DateOfBirth = new DateTime(2014, 1, 1), State = "SP", City = "Campinas", SchoolID = schoolB.ID, School = schoolB, Address = "Rua B", NameOfPersonResponsible = "RB", TenantId = tenantB, CreatedAt = created, IsActive = true };
            db.Students.AddRange(sA, sB);

            db.Reports.Add(new Report { ID = Guid.NewGuid(), StudentID = sA.ID, Student = sA, ReportStatus = Status.Complete, DocumentStatus = Status.Complete, CreatedAt = created });
            db.Reports.Add(new Report { ID = Guid.NewGuid(), StudentID = sB.ID, Student = sB, ReportStatus = Status.Complete, DocumentStatus = Status.Complete, CreatedAt = created });
            await db.SaveChangesAsync();

            var ctrl = DashboardTestHelpers.CreateStatisticsController(db, userManager, DashboardTestHelpers.MakePrivateTenant(tenantA, plan), tenantA);

            var baseDashOk = Assert.IsType<OkObjectResult>(await ctrl.GetDashboardSummary(new DashboardFilter()));
            var baseDashJson = JsonSerializer.Serialize(Assert.IsType<ApiResponse<DashboardSummaryResponse>>(baseDashOk.Value).Data, WebJsonOptions);

            var baseStatsOk = Assert.IsType<OkObjectResult>(await ctrl.GetStatisticsSummary(new StatisticFilter()));
            var baseStatsJson = JsonSerializer.Serialize(Assert.IsType<ApiResponse<StatisticsResponse>>(baseStatsOk.Value).Data, WebJsonOptions);

            string? stateArg = (schoolChoice % 3) switch { 0 => "SP", 1 => freeState, _ => "ZZ" };
            string? cityArg = (schoolChoice % 3) switch { 0 => "Campinas", 1 => freeCity, _ => "Inexistente" };
            Guid? schoolIdArg = (schoolChoice % 4) switch
            {
                0 => schoolB.ID,
                1 => Guid.NewGuid(),
                2 => Guid.Empty,
                _ => null
            };

            var filteredDashOk = Assert.IsType<OkObjectResult>(await ctrl.GetDashboardSummary(new DashboardFilter
            {
                State = stateArg,
                City = cityArg,
                SchoolID = schoolIdArg
            }));
            var filteredDashData = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(filteredDashOk.Value).Data!;
            var filteredDashJson = JsonSerializer.Serialize(filteredDashData, WebJsonOptions);

            var filteredStatsOk = Assert.IsType<OkObjectResult>(await ctrl.GetStatisticsSummary(new StatisticFilter
            {
                State = stateArg,
                City = cityArg,
                SchoolID = schoolIdArg
            }));
            var filteredStatsData = Assert.IsType<ApiResponse<StatisticsResponse>>(filteredStatsOk.Value).Data!;
            var filteredStatsJson = JsonSerializer.Serialize(filteredStatsData, WebJsonOptions);

            return filteredDashJson == baseDashJson &&
                   filteredStatsJson == baseStatsJson &&
                   filteredDashData.TotalStudents == 1 &&
                   filteredStatsData.TotalStudents == 1;
        }
    }
}
