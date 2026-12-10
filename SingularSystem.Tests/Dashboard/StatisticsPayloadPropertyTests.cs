using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    public sealed class StatisticsPayloadPropertyTests
    {
        private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

        private static readonly HashSet<string> DashboardMantidos = new()
        {
            nameof(DashboardSummaryResponse.TotalStudents),
            nameof(DashboardSummaryResponse.TotalStudentsLastMonth),
            nameof(DashboardSummaryResponse.TotalPAEEs),
            nameof(DashboardSummaryResponse.TotalPAEEsCompleted),
            nameof(DashboardSummaryResponse.TotalPAEEsLast30Days),
            nameof(DashboardSummaryResponse.TotalPEIsCompleted),
            nameof(DashboardSummaryResponse.TotalPEIsLast30Days),
            nameof(DashboardSummaryResponse.TotalCaseStudies),
            nameof(DashboardSummaryResponse.TotalCaseStudiesCompleted),
            nameof(DashboardSummaryResponse.TotalProcessesInProgress),
            nameof(DashboardSummaryResponse.DistributionPerGenre),
            nameof(DashboardSummaryResponse.TypeOfRegistration),
            nameof(DashboardSummaryResponse.TypeOfDisability),
            nameof(DashboardSummaryResponse.StudentsByAge),
            nameof(DashboardSummaryResponse.NumberOfTotalRegistrationsPerMonth),
            nameof(DashboardSummaryResponse.NumberOfAEERegistrationsPerMonth),
        };

        private static readonly HashSet<string> DashboardRelatorio = new()
        {
            nameof(DashboardSummaryResponse.TotalReports),
            nameof(DashboardSummaryResponse.TotalReportsLast30Days),
            nameof(DashboardSummaryResponse.TotalBiopsychosocialReportsCompleted),
            nameof(DashboardSummaryResponse.TotalBiopsychosocialReportsInProgress),
            nameof(DashboardSummaryResponse.TotalBiopsychosocialReportsPendingSignature),
            nameof(DashboardSummaryResponse.PsychologistFinished),
            nameof(DashboardSummaryResponse.PsychologistInProgress),
            nameof(DashboardSummaryResponse.PsychologistSigned),
            nameof(DashboardSummaryResponse.PsychopedagogueFinished),
            nameof(DashboardSummaryResponse.PsychopedagogueInProgress),
            nameof(DashboardSummaryResponse.PsychopedagogueSigned),
            nameof(DashboardSummaryResponse.SocialWorkerFinished),
            nameof(DashboardSummaryResponse.SocialWorkerInProgress),
            nameof(DashboardSummaryResponse.SocialWorkerSigned),
            nameof(DashboardSummaryResponse.NumberOfReportsPerMonth),
            nameof(DashboardSummaryResponse.NumberOfProfessionalsPerArea),
            nameof(DashboardSummaryResponse.Reports),
        };

        private static readonly HashSet<string> DashboardGeograficos = new()
        {
            nameof(DashboardSummaryResponse.TotalSchools),
            nameof(DashboardSummaryResponse.NumberOfStudentsPerSchool),
            nameof(DashboardSummaryResponse.NumberOfStudentsPerCity),
            nameof(DashboardSummaryResponse.NumberOfConfiguredTotalStudentsPerCity),
            nameof(DashboardSummaryResponse.TotalConfiguredStudentsAcrossCities),
            nameof(DashboardSummaryResponse.SelectedCityRegisteredStudents),
            nameof(DashboardSummaryResponse.SelectedCityConfiguredStudents),
            nameof(DashboardSummaryResponse.SelectedCityCoveragePercentage),
        };

        private static readonly HashSet<string> DashboardIdentificacao = new()
        {
            nameof(DashboardSummaryResponse.TenantOwnerName),
        };

        private static readonly HashSet<string> StatsMantidos = new()
        {
            nameof(StatisticsResponse.TotalStudents),
            nameof(StatisticsResponse.TotalStudentsComparedToLastMonth),
            nameof(StatisticsResponse.TotalStudentsLastMonth),
            nameof(StatisticsResponse.DistributionPerTypeOfDisability),
            nameof(StatisticsResponse.NumberOfStudentsPerMonth),
        };

        private static readonly HashSet<string> StatsRelatorio = new()
        {
            nameof(StatisticsResponse.TotalReports),
            nameof(StatisticsResponse.TotalReportsComparedToLastMonth),
            nameof(StatisticsResponse.TotalReportsLast30Days),
            nameof(StatisticsResponse.ReportCompletionPercentage),
            nameof(StatisticsResponse.ReportCompletionPercentageComparedToLastMonth),
            nameof(StatisticsResponse.NumberOfReportsPerMonth),
        };

        private static readonly HashSet<string> StatsGeograficos = new()
        {
            nameof(StatisticsResponse.TotalCities),
            nameof(StatisticsResponse.TotalCitiesThisMonth),
            nameof(StatisticsResponse.NumberOfTotalRegistrationsPerCities),
            nameof(StatisticsResponse.NumberOfAEERegistrationsPerCities),
        };

        private static string ToCamelCase(string name) =>
            char.ToLowerInvariant(name[0]) + name[1..];

        // Feature: modulo-3-3b-dashboard-por-plano, Property 12: O payload de estatísticas segue o plano e o Público é idêntico ao baseline
        // Validates: Requirements 8.1, 8.3, 8.4, 8.5, 8.6, 8.11, 10.6, 12.1
        [Property(MaxTest = 100)]
        public Property Payload_Follows_Plan_And_DTO_Properties_Are_Fully_Classified(
            byte sexChoice,
            bool filterByYear2025,
            byte monthChoice)
        {
            // 1. Verificação por reflexão dos dois DTOs
            var dashProps = typeof(DashboardSummaryResponse).GetProperties(BindingFlags.Public | BindingFlags.Instance);
            foreach (var prop in dashProps)
            {
                int groups =
                    (DashboardMantidos.Contains(prop.Name) ? 1 : 0) +
                    (DashboardRelatorio.Contains(prop.Name) ? 1 : 0) +
                    (DashboardGeograficos.Contains(prop.Name) ? 1 : 0) +
                    (DashboardIdentificacao.Contains(prop.Name) ? 1 : 0);
                if (groups != 1) return false.ToProperty();
            }

            var statsProps = typeof(StatisticsResponse).GetProperties(BindingFlags.Public | BindingFlags.Instance);
            foreach (var prop in statsProps)
            {
                int groups =
                    (StatsMantidos.Contains(prop.Name) ? 1 : 0) +
                    (StatsRelatorio.Contains(prop.Name) ? 1 : 0) +
                    (StatsGeograficos.Contains(prop.Name) ? 1 : 0);
                if (groups != 1) return false.ToProperty();
            }

            return VerifyPayloadAsync(sexChoice, filterByYear2025, monthChoice).GetAwaiter().GetResult().ToProperty();
        }

        private static async Task<bool> VerifyPayloadAsync(byte sexChoice, bool filterByYear2025, byte monthChoice)
        {
            var (db, userManager) = await DashboardTestHelpers.CreateInMemoryIdentityAsync($"p12-{Guid.NewGuid()}");

            var tenantA = "tenant-a-owner";
            var tenantB = "tenant-b-owner";

            var ownerA = new ApplicationUser { Id = tenantA, UserName = "a@test.com", Email = "a@test.com", FullName = "Titular Tenant A", IsActive = true };
            var ownerB = new ApplicationUser { Id = tenantB, UserName = "b@test.com", Email = "b@test.com", FullName = "Titular Tenant B", IsActive = true };
            var publicUser = new ApplicationUser { Id = "pub-u", UserName = "pub@test.com", Email = "pub@test.com", FullName = "Secretaria", State = "PI", City = "Piripiri", IsActive = true };
            var adminUser = new ApplicationUser { Id = "adm-u", UserName = "adm@test.com", Email = "adm@test.com", FullName = "Admin", State = "PI", City = "Piripiri", IsActive = true };

            await userManager.CreateAsync(ownerA);
            await userManager.AddToRoleAsync(ownerA, "Teacher");
            await userManager.CreateAsync(ownerB);
            await userManager.AddToRoleAsync(ownerB, "Teacher");
            await userManager.CreateAsync(publicUser);
            await userManager.AddToRoleAsync(publicUser, "Secretary");
            await userManager.CreateAsync(adminUser);
            await userManager.AddToRoleAsync(adminUser, "Admin");

            var schoolPub = new School { ID = Guid.NewGuid(), Name = "Escola Pub", State = "PI", City = "Piripiri", IsActive = true };
            db.Schools.Add(schoolPub);

            var created2025 = new DateTime(2025, 3, 15, 10, 0, 0, DateTimeKind.Utc);
            var sA1 = new Student { ID = Guid.NewGuid(), FullName = "Aluno A1", Sex = Sex.Female, DateOfBirth = new DateTime(2015, 1, 1), State = "PI", City = "Piripiri", Address = "Rua A", NameOfPersonResponsible = "Resp A", TenantId = tenantA, CreatedAt = created2025, IsActive = true };
            var sB1 = new Student { ID = Guid.NewGuid(), FullName = "Aluno B1", Sex = Sex.Male, DateOfBirth = new DateTime(2014, 1, 1), State = "SP", City = "Campinas", Address = "Rua B", NameOfPersonResponsible = "Resp B", TenantId = tenantB, CreatedAt = created2025, IsActive = true };
            var sPub = new Student { ID = Guid.NewGuid(), FullName = "Aluno Pub", Sex = Sex.Female, DateOfBirth = new DateTime(2016, 1, 1), State = "PI", City = "Piripiri", SchoolID = schoolPub.ID, School = schoolPub, Address = "Rua P", NameOfPersonResponsible = "Resp P", TenantId = null, CreatedAt = created2025, IsActive = true };
            db.Students.AddRange(sA1, sB1, sPub);

            db.PAEEs.Add(new PAEE { ID = Guid.NewGuid(), StudentID = sA1.ID, Student = sA1, Portage = new PortageGuide { ID = Guid.NewGuid(), StudentID = sA1.ID }, AcademicRecord = "A", MedicalReport = "M", Medications = "N", FollowUp = "F", CompositionOfAssisting = "C", AdditionalObservations = "O", DocumentStatus = Status.Complete, TeacherSign = true, CreatedAt = created2025 });
            db.PEIs.Add(new PEI { ID = Guid.NewGuid(), StudentID = sA1.ID, Student = sA1, SchoolYear = 2025, DocumentStatus = Status.Complete, TeacherSign = true, CreatedAt = created2025 });

            db.Reports.Add(new Report { ID = Guid.NewGuid(), StudentID = sA1.ID, Student = sA1, ReportStatus = Status.Complete, DocumentStatus = Status.Complete, CreatedAt = created2025 });
            db.Reports.Add(new Report { ID = Guid.NewGuid(), StudentID = sB1.ID, Student = sB1, ReportStatus = Status.Complete, DocumentStatus = Status.Complete, CreatedAt = created2025 });
            db.Reports.Add(new Report { ID = Guid.NewGuid(), StudentID = sPub.ID, Student = sPub, ReportStatus = Status.Complete, DocumentStatus = Status.Complete, CreatedAt = created2025 });

            await db.SaveChangesAsync();

            var sex = (sexChoice % 3) switch { 0 => "Feminino", 1 => "Masculino", _ => null };
            int? year = filterByYear2025 ? 2025 : null;
            int? month = (monthChoice % 3) == 0 ? 3 : null;
            var filter = new DashboardFilter { Sex = sex, Year = year, Month = month };
            var statFilter = new StatisticFilter { Sex = sex, Year = year?.ToString() };

            async Task<(JsonObject DashJson, DashboardSummaryResponse DashDto, JsonObject StatsJson)> CallPlan(PlanType plan)
            {
                var ctrl = DashboardTestHelpers.CreateStatisticsController(db, userManager, DashboardTestHelpers.MakePrivateTenant(tenantA, plan), tenantA);
                var dRes = Assert.IsType<OkObjectResult>(await ctrl.GetDashboardSummary(filter));
                var dDto = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(dRes.Value).Data!;
                var sRes = Assert.IsType<OkObjectResult>(await ctrl.GetStatisticsSummary(statFilter));
                var sDto = Assert.IsType<ApiResponse<StatisticsResponse>>(sRes.Value).Data!;
                return (
                    JsonNode.Parse(JsonSerializer.Serialize(dDto, WebJsonOptions))!.AsObject(),
                    dDto,
                    JsonNode.Parse(JsonSerializer.Serialize(sDto, WebJsonOptions))!.AsObject());
            }

            var (stdJson, stdDto, stdStats) = await CallPlan(PlanType.Standard);
            var (gldJson, gldDto, gldStats) = await CallPlan(PlanType.Golden);
            var (empJson, empDto, empStats) = await CallPlan(PlanType.Empresa);

            // Standard & Golden omitem todos Campos_Restritos e incluem TenantOwnerName
            foreach (var restricted in DashboardRelatorio.Concat(DashboardGeograficos))
            {
                var camel = ToCamelCase(restricted);
                if (stdJson.ContainsKey(camel) || gldJson.ContainsKey(camel)) return false;
            }
            if (stdDto.TenantOwnerName != "Titular Tenant A" || gldDto.TenantOwnerName != "Titular Tenant A") return false;

            foreach (var restricted in StatsRelatorio.Concat(StatsGeograficos))
            {
                var camel = ToCamelCase(restricted);
                if (stdStats.ContainsKey(camel) || gldStats.ContainsKey(camel)) return false;
            }

            // Empresa omite Campos_Restritos_Geograficos e inclui relatório restrito ao tenantA (totalReports == 1, nunca 2 ou 3)
            foreach (var geo in DashboardGeograficos)
            {
                if (empJson.ContainsKey(ToCamelCase(geo))) return false;
            }
            foreach (var geo in StatsGeograficos)
            {
                if (empStats.ContainsKey(ToCamelCase(geo))) return false;
            }
            int expectedEmpReports = sex == "Masculino" ? 0 : 1;
            if (empDto.TotalReports != expectedEmpReports || empDto.TenantOwnerName != "Titular Tenant A") return false;

            // Campos_Mantidos são iguais entre Standard, Golden e Empresa
            if (stdDto.TotalStudents != gldDto.TotalStudents || stdDto.TotalStudents != empDto.TotalStudents) return false;
            if (stdDto.TotalPAEEs != gldDto.TotalPAEEs || stdDto.TotalPAEEs != empDto.TotalPAEEs) return false;
            if (stdDto.TotalPEIsCompleted != gldDto.TotalPEIsCompleted || stdDto.TotalPEIsCompleted != empDto.TotalPEIsCompleted) return false;

            // Público e Admin recebem todos os campos de relatório e geográficos e omitem TenantOwnerName
            var pubCtrl = DashboardTestHelpers.CreateStatisticsController(db, userManager, DashboardTestHelpers.MakePublicTenant(), publicUser.Id);
            var pubDash = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(Assert.IsType<OkObjectResult>(await pubCtrl.GetDashboardSummary(filter)).Value).Data!;
            var pubDashJson = JsonNode.Parse(JsonSerializer.Serialize(pubDash, WebJsonOptions))!.AsObject();
            if (pubDashJson.ContainsKey("tenantOwnerName")) return false;
            if (!pubDashJson.ContainsKey("totalSchools") || !pubDashJson.ContainsKey("totalReports")) return false;

            var admCtrl = DashboardTestHelpers.CreateStatisticsController(db, userManager, DashboardTestHelpers.MakePublicTenant(), adminUser.Id);
            var admDash = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(Assert.IsType<OkObjectResult>(await admCtrl.GetDashboardSummary(filter)).Value).Data!;
            var admDashJson = JsonNode.Parse(JsonSerializer.Serialize(admDash, WebJsonOptions))!.AsObject();
            if (admDashJson.ContainsKey("tenantOwnerName")) return false;
            if (!admDashJson.ContainsKey("totalSchools") || !admDashJson.ContainsKey("totalReports")) return false;

            return true;
        }
    }
}
