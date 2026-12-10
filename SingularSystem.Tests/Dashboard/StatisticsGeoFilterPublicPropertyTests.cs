using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Mvc;
using SingularSystem.Domain.Statistics;
using SingularSystem.DTOs.Statistics;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Dashboard
{
    public sealed class StatisticsGeoFilterPublicPropertyTests
    {
        // Feature: modulo-3-3b-dashboard-por-plano, Property 15: O Público continua aplicando filtros geográficos
        // Validates: Requirements 9.4, 8.6
        [Property(MaxTest = 100)]
        public Property Public_Continues_Applying_Geographic_Filters(
            byte stateChoice,
            byte cityChoice,
            byte schoolChoice)
        {
            string? state = (stateChoice % 3) switch { 0 => null, 1 => "PI", _ => "SP" };
            string? city = (cityChoice % 3) switch { 0 => null, 1 => "Piripiri", _ => "Teresina" };
            int schoolMode = schoolChoice % 3;

            return VerifyAsync(state, city, schoolMode).GetAwaiter().GetResult().ToProperty();
        }

        private static async Task<bool> VerifyAsync(string? state, string? city, int schoolMode)
        {
            var (db, userManager) = await DashboardTestHelpers.CreateInMemoryIdentityAsync($"p15-{Guid.NewGuid()}");

            var school1 = new School { ID = Guid.NewGuid(), Name = "Escola Piripiri", State = "PI", City = "Piripiri", IsActive = true };
            var school2 = new School { ID = Guid.NewGuid(), Name = "Escola Teresina", State = "PI", City = "Teresina", IsActive = true };
            db.Schools.AddRange(school1, school2);

            var adminUser = new ApplicationUser { Id = "adm", UserName = "adm@t.com", Email = "adm@t.com", FullName = "Admin", State = "PI", City = "Piripiri", IsActive = true };
            await userManager.CreateAsync(adminUser);
            await userManager.AddToRoleAsync(adminUser, "Admin");

            var created = new DateTime(2025, 5, 10, 10, 0, 0, DateTimeKind.Utc);
            var s1 = new Student { ID = Guid.NewGuid(), FullName = "S1", Sex = Sex.Female, DateOfBirth = new DateTime(2015, 1, 1), State = "PI", City = "Piripiri", SchoolID = school1.ID, School = school1, Address = "A", NameOfPersonResponsible = "R", CreatedAt = created, IsActive = true };
            var s2 = new Student { ID = Guid.NewGuid(), FullName = "S2", Sex = Sex.Male, DateOfBirth = new DateTime(2015, 1, 1), State = "PI", City = "Teresina", SchoolID = school2.ID, School = school2, Address = "B", NameOfPersonResponsible = "R", CreatedAt = created, IsActive = true };
            db.Students.AddRange(s1, s2);
            await db.SaveChangesAsync();

            Guid? schoolId = schoolMode switch { 1 => school1.ID, 2 => school2.ID, _ => null };
            var filter = new DashboardFilter { State = state, City = city, SchoolID = schoolId };

            // DashboardFilterScope.Apply devolve a mesma instância para Público/Admin
            if (!ReferenceEquals(DashboardFilterScope.Apply(filter, DashboardFieldAccess.Full), filter))
            {
                return false;
            }
            var sFilter = new StatisticFilter { State = state, City = city, SchoolID = schoolId };
            if (!ReferenceEquals(DashboardFilterScope.Apply(sFilter, DashboardFieldAccess.Full), sFilter))
            {
                return false;
            }

            // Oráculo do filtro geográfico anterior
            var expectedStudents = new List<Student> { s1, s2 };
            if (state != null)
                expectedStudents = expectedStudents.Where(s => Helpers.StateMatches(s.School?.State, state)).ToList();
            if (city != null)
                expectedStudents = expectedStudents.Where(s => Helpers.CityMatches(s.School?.City, city)).ToList();
            if (schoolId != null)
                expectedStudents = expectedStudents.Where(s => s.SchoolID == schoolId).ToList();

            var ctrl = DashboardTestHelpers.CreateStatisticsController(db, userManager, DashboardTestHelpers.MakePublicTenant(), adminUser.Id);
            var ok = Assert.IsType<OkObjectResult>(await ctrl.GetDashboardSummary(filter));
            var dto = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(ok.Value).Data!;

            return dto.TotalStudents == expectedStudents.Count;
        }
    }
}
