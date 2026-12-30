using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Controllers;
using SingularSystem.Domain.Plans;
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
    public sealed class StatisticsPublicBaselineTests
    {
        private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

        private sealed class FakeTenantContext : ITenantContext
        {
            public string? TenantId { get; init; }
            public bool IsPrivatePlan { get; init; }
            public PlanSubscription? Subscription { get; init; }
        }

        private sealed record SeededScenario(
            AppDbContext Db,
            UserManager<ApplicationUser> UserManager,
            ApplicationUser PublicUser,
            ApplicationUser AdminUser,
            List<Student> Students,
            List<Report> Reports,
            List<PAEE> Paees,
            List<PEI> Peis,
            List<School> Schools
        );

        private static string GetBaselinesDirectory()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !System.IO.File.Exists(Path.Combine(dir.FullName, "SingularSystem.Tests.csproj")))
            {
                dir = dir.Parent;
            }
            Assert.NotNull(dir);
            return Path.Combine(dir!.FullName, "Baselines");
        }

        private static async Task<SeededScenario> CreateSeededScenarioAsync(bool withClockRelativeData)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"baseline-{Guid.NewGuid()}")
                .Options;
            var db = new AppDbContext(options);

            var roleStore = new RoleStore<IdentityRole>(db);
            var roleManager = new RoleManager<IdentityRole>(
                roleStore,
                Array.Empty<IRoleValidator<IdentityRole>>(),
                new UpperInvariantLookupNormalizer(),
                new IdentityErrorDescriber(),
                NullLogger<RoleManager<IdentityRole>>.Instance);

            foreach (var roleName in new[] { "Admin", "Secretary", "SocialWork", "Psychologist", "Psychopedagogue" })
            {
                await roleManager.CreateAsync(new IdentityRole(roleName));
            }

            var userStore = new UserStore<ApplicationUser, IdentityRole, AppDbContext>(db);
            var userManager = new UserManager<ApplicationUser>(
                userStore,
                Options.Create(new IdentityOptions()),
                new PasswordHasher<ApplicationUser>(),
                Array.Empty<IUserValidator<ApplicationUser>>(),
                Array.Empty<IPasswordValidator<ApplicationUser>>(),
                new UpperInvariantLookupNormalizer(),
                new IdentityErrorDescriber(),
                null,
                NullLogger<UserManager<ApplicationUser>>.Instance);

            var school1 = new School
            {
                ID = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Name = "Escola Municipal Alfa",
                State = "PI",
                City = "Piripiri",
                CreatedAt = withClockRelativeData ? DateTime.Today : new DateTime(2025, 2, 10, 10, 0, 0, DateTimeKind.Utc),
                IsActive = true
            };
            var school2 = new School
            {
                ID = Guid.Parse("22222222-2222-2222-2222-222222222222"),
                Name = "Escola Municipal Beta",
                State = "PI",
                City = "Teresina",
                CreatedAt = new DateTime(2025, 3, 15, 10, 0, 0, DateTimeKind.Utc),
                IsActive = true
            };
            db.Schools.AddRange(school1, school2);

            var publicUser = new ApplicationUser
            {
                Id = "user-public-secretary",
                UserName = "sec.piripiri@example.com",
                Email = "sec.piripiri@example.com",
                FullName = "Secretaria Municipal",
                State = "PI",
                City = "Piripiri",
                Sex = Sex.Female,
                IsActive = true,
                SchoolID = school1.ID
            };
            var adminUser = new ApplicationUser
            {
                Id = "user-admin",
                UserName = "admin@example.com",
                Email = "admin@example.com",
                FullName = "Admin Sistema",
                State = "PI",
                City = "Piripiri",
                Sex = Sex.Male,
                IsActive = true
            };
            var psychUser = new ApplicationUser
            {
                Id = "user-psych-1",
                UserName = "psych@example.com",
                Email = "psych@example.com",
                FullName = "Psicologa Teste",
                State = "PI",
                City = "Piripiri",
                Sex = Sex.Female,
                IsActive = true
            };
            var psychopedUser = new ApplicationUser
            {
                Id = "user-psychoped-1",
                UserName = "psychoped@example.com",
                Email = "psychoped@example.com",
                FullName = "Psicopedagoga Teste",
                State = "PI",
                City = "Piripiri",
                Sex = Sex.Female,
                IsActive = true
            };
            var socialUser = new ApplicationUser
            {
                Id = "user-social-1",
                UserName = "social@example.com",
                Email = "social@example.com",
                FullName = "Assistente Social Teste",
                State = "PI",
                City = "Piripiri",
                Sex = Sex.Male,
                IsActive = true
            };

            await userManager.CreateAsync(publicUser);
            await userManager.AddToRoleAsync(publicUser, "Secretary");
            await userManager.CreateAsync(adminUser);
            await userManager.AddToRoleAsync(adminUser, "Admin");
            await userManager.CreateAsync(psychUser);
            await userManager.AddToRoleAsync(psychUser, "Psychologist");
            await userManager.CreateAsync(psychopedUser);
            await userManager.AddToRoleAsync(psychopedUser, "Psychopedagogue");
            await userManager.CreateAsync(socialUser);
            await userManager.AddToRoleAsync(socialUser, "SocialWork");

            var today = DateTime.Today;
            var now = DateTime.Now;
            var olderCreated = new DateTime(2025, 4, 20, 12, 0, 0, DateTimeKind.Utc);
            var recentCreated = withClockRelativeData ? now.AddDays(-5) : olderCreated;

            var student1 = new Student
            {
                ID = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
                FullName = "Ana Clara",
                Sex = Sex.Female,
                DateOfBirth = withClockRelativeData ? new DateTime(today.Year - 10, 1, 1) : new DateTime(2016, 1, 1),
                Address = "Rua A, 10",
                State = "PI",
                City = "Piripiri",
                SchoolID = school1.ID,
                School = school1,
                RegistrationType = "AEE",
                NameOfPersonResponsible = "Maria Clara",
                CreatedAt = recentCreated,
                IsActive = true
            };
            var student2 = new Student
            {
                ID = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
                FullName = "Bruno Lima",
                Sex = Sex.Male,
                DateOfBirth = withClockRelativeData ? new DateTime(today.Year - 12, 1, 1) : new DateTime(2014, 1, 1),
                Address = "Rua B, 20",
                State = "PI",
                City = "Piripiri",
                SchoolID = school1.ID,
                School = school1,
                RegistrationType = "Geral",
                NameOfPersonResponsible = "Jose Lima",
                CreatedAt = withClockRelativeData ? new DateTime(today.Year, today.Month, 1).AddDays(-2) : olderCreated,
                IsActive = true
            };
            var student3 = new Student
            {
                ID = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
                FullName = "Carla Souza",
                Sex = Sex.Female,
                DateOfBirth = withClockRelativeData ? new DateTime(today.Year - 8, 1, 1) : new DateTime(2018, 1, 1),
                Address = "Rua C, 30",
                State = "PI",
                City = "Teresina",
                SchoolID = school2.ID,
                School = school2,
                RegistrationType = "Geral",
                NameOfPersonResponsible = "Paula Souza",
                CreatedAt = olderCreated,
                IsActive = true
            };
            var students = new List<Student> { student1, student2, student3 };
            db.Students.AddRange(students);

            var target1 = new MunicipalityStudentTarget
            {
                ID = Guid.Parse("33333333-3333-3333-3333-333333333333"),
                State = "PI",
                City = "Piripiri",
                TotalStudents = 50,
                CreatedAt = new DateTime(2025, 1, 10, 10, 0, 0, DateTimeKind.Utc)
            };
            db.MunicipalityStudentTargets.Add(target1);

            var ppq1 = new PsychopedagogueQuestionnaire
            {
                ID = Guid.Parse("44444444-4444-4444-4444-444444444441"),
                StudentID = student1.ID,
                UserID = psychopedUser.Id,
                ComportamentalObservations = "Obs",
                NotebookObservations = "Obs",
                JustificationForClassification = "Just",
                CreatedAt = olderCreated,
                TypeOfDisability = new List<PsychopedagogueQuestionnaire_TypeOfDisability>
                {
                    new() { ID = Guid.NewGuid(), Disability = TypeOfDisability.LowVision }
                },
                TypeOfDisorder = new List<PsychopedagogueQuestionnaire_TypeOfDisorder>()
            };
            db.PsychopedagogueQuestionnaires.Add(ppq1);

            var ppReport1 = new PsychopedagogueReport
            {
                ID = Guid.Parse("55555555-5555-5555-5555-555555555551"),
                StudentID = student1.ID,
                UserID = psychopedUser.Id,
                PsychopedagogueQuestionnaire = ppq1,
                CognitiveAssessment = new CognitiveAssessment
                {
                    ID = Guid.NewGuid(),
                    Score = 80,
                    Percentage = 80,
                    Result = CognitiveResult.WithinExpected,
                    CreatedAt = olderCreated
                },
                CreatedAt = olderCreated,
                UnifiedAt = olderCreated
            };
            var psychReport1 = new PsychologistReport
            {
                ID = Guid.Parse("55555555-5555-5555-5555-555555555552"),
                StudentID = student1.ID,
                UserID = psychUser.Id,
                AdaptiveBehaviorScaleDI = new AdaptiveBehaviorScaleDI
                {
                    ID = Guid.NewGuid(),
                    Score = 20,
                    Result = ScaleDIResult.NoDevelopmentalDelay,
                    CreatedAt = olderCreated
                },
                SnapIVQuestionnaire = new SnapIVQuestionnaire
                {
                    ID = Guid.NewGuid(),
                    StudentID = student1.ID,
                    Result = SnapIVResult.None,
                    CreatedAt = olderCreated
                },
                PsychologistQuestionnaire = new PsychologistQuestionnaire
                {
                    ID = Guid.NewGuid(),
                    StudentID = student1.ID,
                    UserID = psychUser.Id,
                    CreatedAt = olderCreated
                },
                CreatedAt = olderCreated,
                UnifiedAt = olderCreated
            };
            var swReport1 = new SocialWorkerReport
            {
                ID = Guid.Parse("55555555-5555-5555-5555-555555555553"),
                StudentID = student1.ID,
                UserID = socialUser.Id,
                CreatedAt = olderCreated
            };

            var report1 = new Report
            {
                ID = Guid.Parse("66666666-6666-6666-6666-666666666661"),
                StudentID = student1.ID,
                Student = student1,
                ReportStatus = Status.Complete,
                DocumentStatus = Status.Complete,
                SocialWorkerReportID = swReport1.ID,
                SocialWorkerReport = swReport1,
                PsychologistReportID = psychReport1.ID,
                PsychologistReport = psychReport1,
                PsychopedagogueReportID = ppReport1.ID,
                PsychopedagogueReport = ppReport1,
                SocialWorkerSign = true,
                PsychologistSign = true,
                PsychopedagogueSign = true,
                SocialWorkerSignedAt = olderCreated,
                PsychologistSignedAt = olderCreated,
                PsychopedagogueSignedAt = olderCreated,
                UnifiedAt = olderCreated,
                CreatedAt = recentCreated
            };
            var reports = new List<Report> { report1 };
            db.Reports.AddRange(reports);

            var paee1 = new PAEE
            {
                ID = Guid.Parse("77777777-7777-7777-7777-777777777771"),
                StudentID = student1.ID,
                Student = student1,
                Portage = new PortageGuide
                {
                    ID = Guid.NewGuid(),
                    StudentID = student1.ID,
                    CreatedAt = olderCreated
                },
                AcademicRecord = "Rec",
                MedicalReport = "Med",
                Medications = "None",
                FollowUp = "Follow",
                CompositionOfAssisting = "Comp",
                AdditionalObservations = "Obs",
                DocumentStatus = Status.Complete,
                TeacherSign = true,
                SignedAt = recentCreated,
                CreatedAt = recentCreated
            };
            var paees = new List<PAEE> { paee1 };
            db.PAEEs.AddRange(paees);

            var pei1 = new PEI
            {
                ID = Guid.Parse("88888888-8888-8888-8888-888888888881"),
                StudentID = student1.ID,
                Student = student1,
                SchoolYear = 2025,
                DocumentStatus = Status.Complete,
                TeacherSign = true,
                SignedAt = recentCreated,
                CreatedAt = recentCreated
            };
            var peis = new List<PEI> { pei1 };
            db.PEIs.AddRange(peis);

            var screening1 = new RegularTeacherScreening
            {
                ID = Guid.Parse("99999999-9999-9999-9999-999999999991"),
                StudentID = student2.ID,
                Student = student2,
                CreatedAt = olderCreated
            };
            var rtq1 = new RegularTeacherQuestionnaire
            {
                ID = Guid.Parse("99999999-9999-9999-9999-999999999992"),
                StudentID = student2.ID,
                Student = student2,
                ClassroomDevelopment = "Ok",
                ClassroomBehavior = "Ok",
                MainDifficulties = "None",
                LearningCharacteristics = "Ok",
                ReadingAndWritingDescription = "Ok",
                LogicalMathematicalReasoningDescription = "Ok",
                CompletesSchoolActivities = "Yes",
                CompletesHomework = "Yes",
                ReactionToFrustration = "Ok",
                InappropriateBehaviorDescription = "None",
                DifficultyWorkingInGroup = "No",
                DifficultyOrganizingTasks = "No",
                PeerAcceptance = "Yes",
                BehaviorObservations = "Ok",
                DevelopmentObservations = "Ok",
                CreatedAt = olderCreated
            };
            var caseStudy1 = new RegularTeacherEvaluationDocument
            {
                ID = Guid.Parse("99999999-9999-9999-9999-999999999993"),
                StudentID = student2.ID,
                Student = student2,
                RegularTeacherScreeningID = screening1.ID,
                RegularTeacherScreening = screening1,
                RegularTeacherQuestionnaireID = rtq1.ID,
                RegularTeacherQuestionnaire = rtq1,
                DocumentStatus = Status.Complete,
                TeacherSign = true,
                CreatedAt = olderCreated
            };
            db.RegularTeacherScreenings.Add(screening1);
            db.RegularTeacherQuestionnaires.Add(rtq1);
            db.RegularTeacherEvaluationDocuments.Add(caseStudy1);

            await db.SaveChangesAsync();

            return new SeededScenario(db, userManager, publicUser, adminUser, students, reports, paees, peis, new List<School> { school1, school2 });
        }

        private static StatisticsController CreateController(SeededScenario scenario, ApplicationUser caller)
        {
            var tenantContext = new FakeTenantContext { IsPrivatePlan = false, TenantId = null, Subscription = null };
            var policy = new DashboardStatisticsPolicy();
            var tenantReader = new DashboardTenantReader(
                new TenantProfessionalConfigService(new TenantProfessionalConfigRepository(scenario.Db)),
                scenario.UserManager);
            var controller = new StatisticsController(
                scenario.Db,
                NullLogger<StatisticsController>.Instance,
                scenario.UserManager,
                tenantContext,
                policy,
                tenantReader);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, caller.Id)
                    }, "Test"))
                }
            };
            return controller;
        }

        private static void MaskDictionaryValues(JsonObject obj, string propertyName)
        {
            if (obj[propertyName] is JsonObject dict)
            {
                foreach (var key in dict.Select(kvp => kvp.Key).ToList())
                {
                    dict[key] = "__CLOCK_MASKED__";
                }
            }
        }

        private static JsonNode MaskDashboardClockFields(DashboardSummaryResponse dto)
        {
            var json = JsonSerializer.Serialize(dto, WebJsonOptions);
            var node = JsonNode.Parse(json)!.AsObject();

            node["totalPAEEsLast30Days"] = "__CLOCK_MASKED__";
            node["totalPEIsLast30Days"] = "__CLOCK_MASKED__";
            node["totalStudentsLastMonth"] = "__CLOCK_MASKED__";
            node["totalReportsLast30Days"] = "__CLOCK_MASKED__";

            MaskDictionaryValues(node, "studentsByAge");
            MaskDictionaryValues(node, "numberOfTotalRegistrationsPerMonth");
            MaskDictionaryValues(node, "numberOfAEERegistrationsPerMonth");
            MaskDictionaryValues(node, "numberOfReportsPerMonth");

            if (node["reports"] is JsonArray reports)
            {
                foreach (var item in reports)
                {
                    if (item is JsonObject rep && rep["student"] is JsonObject student)
                    {
                        student["age"] = "__CLOCK_MASKED__";
                    }
                }
            }

            return node;
        }

        private static JsonNode MaskStatisticsClockFields(StatisticsResponse dto)
        {
            var json = JsonSerializer.Serialize(dto, WebJsonOptions);
            var node = JsonNode.Parse(json)!.AsObject();

            node["totalStudentsComparedToLastMonth"] = "__CLOCK_MASKED__";
            node["totalReportsComparedToLastMonth"] = "__CLOCK_MASKED__";
            node["totalCitiesThisMonth"] = "__CLOCK_MASKED__";
            node["reportCompletionPercentageComparedToLastMonth"] = "__CLOCK_MASKED__";

            MaskDictionaryValues(node, "numberOfReportsPerMonth");
            MaskDictionaryValues(node, "numberOfStudentsPerMonth");

            return node;
        }

        private static string SerializeCombinedBaseline(DashboardSummaryResponse dashboard, StatisticsResponse statistics)
        {
            var root = new JsonObject
            {
                ["dashboard"] = MaskDashboardClockFields(dashboard),
                ["statistics"] = MaskStatisticsClockFields(statistics)
            };
            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }

        [Fact]
        public async Task Publico_And_Admin_Match_Static_Baseline_Json()
        {
            var scenario = await CreateSeededScenarioAsync(withClockRelativeData: false);
            var baselinesDir = GetBaselinesDirectory();
            Directory.CreateDirectory(baselinesDir);

            // Público (Secretary in Piripiri - PI)
            var publicController = CreateController(scenario, scenario.PublicUser);
            var publicDashOk = Assert.IsType<OkObjectResult>(await publicController.GetDashboardSummary(new DashboardFilter()));
            var publicDashResp = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(publicDashOk.Value);
            var publicStatsOk = Assert.IsType<OkObjectResult>(await publicController.GetStatisticsSummary(new StatisticFilter()));
            var publicStatsResp = Assert.IsType<ApiResponse<StatisticsResponse>>(publicStatsOk.Value);

            var actualPublicJson = SerializeCombinedBaseline(publicDashResp.Data!, publicStatsResp.Data!);
            var publicBaselinePath = Path.Combine(baselinesDir, "statistics-publico.json");
            Assert.True(System.IO.File.Exists(publicBaselinePath), $"Baseline file not found: {publicBaselinePath}");
            var expectedPublicJson = await System.IO.File.ReadAllTextAsync(publicBaselinePath);
            Assert.Equal(expectedPublicJson.Replace("\r\n", "\n"), actualPublicJson.Replace("\r\n", "\n"));

            // Admin
            var adminController = CreateController(scenario, scenario.AdminUser);
            var adminDashOk = Assert.IsType<OkObjectResult>(await adminController.GetDashboardSummary(new DashboardFilter()));
            var adminDashResp = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(adminDashOk.Value);
            var adminStatsOk = Assert.IsType<OkObjectResult>(await adminController.GetStatisticsSummary(new StatisticFilter()));
            var adminStatsResp = Assert.IsType<ApiResponse<StatisticsResponse>>(adminStatsOk.Value);

            var actualAdminJson = SerializeCombinedBaseline(adminDashResp.Data!, adminStatsResp.Data!);
            var adminBaselinePath = Path.Combine(baselinesDir, "statistics-admin.json");
            Assert.True(System.IO.File.Exists(adminBaselinePath), $"Baseline file not found: {adminBaselinePath}");
            var expectedAdminJson = await System.IO.File.ReadAllTextAsync(adminBaselinePath);
            Assert.Equal(expectedAdminJson.Replace("\r\n", "\n"), actualAdminJson.Replace("\r\n", "\n"));
        }

        [Fact]
        public async Task Publico_And_Admin_Clock_Dependent_Fields_Match_Seeded_Relative_Dates()
        {
            var scenario = await CreateSeededScenarioAsync(withClockRelativeData: true);

            var publicController = CreateController(scenario, scenario.PublicUser);
            var publicDashOk = Assert.IsType<OkObjectResult>(await publicController.GetDashboardSummary(new DashboardFilter()));
            var publicDash = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(publicDashOk.Value).Data!;
            var publicStatsOk = Assert.IsType<OkObjectResult>(await publicController.GetStatisticsSummary(new StatisticFilter()));
            var publicStats = Assert.IsType<ApiResponse<StatisticsResponse>>(publicStatsOk.Value).Data!;

            var adminController = CreateController(scenario, scenario.AdminUser);
            var adminDashOk = Assert.IsType<OkObjectResult>(await adminController.GetDashboardSummary(new DashboardFilter()));
            var adminDash = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(adminDashOk.Value).Data!;
            var adminStatsOk = Assert.IsType<OkObjectResult>(await adminController.GetStatisticsSummary(new StatisticFilter()));
            var adminStats = Assert.IsType<ApiResponse<StatisticsResponse>>(adminStatsOk.Value).Data!;

            var now = DateTime.Now;
            var today = DateTime.Today;
            var currentYear = now.Year;
            var firstDayOfThisMonth = new DateTime(today.Year, today.Month, 1);
            var lastDayOfLastMonth = firstDayOfThisMonth.AddDays(-1);
            var firstDayOfLastMonth = new DateTime(lastDayOfLastMonth.Year, lastDayOfLastMonth.Month, 1);

            var piripiriStudents = scenario.Students.Where(s => s.City == "Piripiri").ToList();
            var expectedPublicStudentsLastMonth = piripiriStudents.Count(s => s.CreatedAt.Year == now.Year && s.CreatedAt.Month == now.Month);
            Assert.Equal(expectedPublicStudentsLastMonth, publicDash.TotalStudentsLastMonth);
            Assert.Equal(
                scenario.Students.Count(s => s.CreatedAt.Year == now.Year && s.CreatedAt.Month == now.Month),
                adminDash.TotalStudentsLastMonth);

            Assert.Equal(
                scenario.Reports.Count(r => r.Student!.City == "Piripiri" && r.CreatedAt >= now.AddDays(-30) && r.CreatedAt <= now),
                publicDash.TotalReportsLast30Days);
            Assert.Equal(
                scenario.Paees.Count(p => p.Student!.City == "Piripiri" && (p.SignedAt ?? p.CreatedAt) >= now.AddDays(-30) && (p.SignedAt ?? p.CreatedAt) <= now),
                publicDash.TotalPAEEsLast30Days);
            Assert.Equal(
                scenario.Peis.Count(p => p.Student!.City == "Piripiri" && (p.SignedAt ?? p.CreatedAt) >= now.AddDays(-30) && (p.SignedAt ?? p.CreatedAt) <= now),
                publicDash.TotalPEIsLast30Days);

            var monthKey = new DateTime(currentYear, now.AddDays(-5).Month, 1).ToString("MMMM", new CultureInfo("pt-BR"));
            Assert.Equal(
                piripiriStudents.Count(s => s.CreatedAt.Year == currentYear && s.CreatedAt.Month == now.AddDays(-5).Month),
                publicDash.NumberOfTotalRegistrationsPerMonth![monthKey]);
            Assert.Equal(
                piripiriStudents.Count(s => s.RegistrationType == "AEE" && s.CreatedAt.Year == currentYear && s.CreatedAt.Month == now.AddDays(-5).Month),
                publicDash.NumberOfAEERegistrationsPerMonth![monthKey]);
            Assert.Equal(
                scenario.Reports.Count(r => r.Student!.City == "Piripiri" && r.CreatedAt.Year == currentYear && r.CreatedAt.Month == now.AddDays(-5).Month),
                publicDash.NumberOfReportsPerMonth![monthKey]);

            Assert.Equal(1, publicDash.StudentsByAge!["10"]);
            Assert.Equal(1, publicDash.StudentsByAge["12"]);
            Assert.Equal(1, adminDash.StudentsByAge!["8"]);

            var expectedPublicCitiesThisMonth = scenario.Schools
                .Where(s => s.City == "Piripiri" && s.CreatedAt >= firstDayOfThisMonth && s.CreatedAt <= today)
                .Select(s => s.City).Distinct().Count();
            var expectedAdminCitiesThisMonth = scenario.Schools
                .Where(s => s.CreatedAt >= firstDayOfThisMonth && s.CreatedAt <= today)
                .Select(s => s.City).Distinct().Count();
            Assert.Equal(expectedPublicCitiesThisMonth, publicStats.TotalCitiesThisMonth);
            Assert.Equal(expectedAdminCitiesThisMonth, adminStats.TotalCitiesThisMonth);

            var publicLastMonthCount = piripiriStudents.Count(s => s.CreatedAt >= firstDayOfLastMonth && s.CreatedAt <= lastDayOfLastMonth);
            var expectedPublicVar = publicLastMonthCount > 0 ? ((double)(piripiriStudents.Count - publicLastMonthCount) / publicLastMonthCount) * 100 : 100;
            var adminLastMonthCount = scenario.Students.Count(s => s.CreatedAt >= firstDayOfLastMonth && s.CreatedAt <= lastDayOfLastMonth);
            var expectedAdminVar = adminLastMonthCount > 0 ? ((double)(scenario.Students.Count - adminLastMonthCount) / adminLastMonthCount) * 100 : 100;
            Assert.Equal(expectedPublicVar, publicStats.TotalStudentsComparedToLastMonth);
            Assert.Equal(expectedAdminVar, adminStats.TotalStudentsComparedToLastMonth);
        }
    }
}
