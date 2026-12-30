using System;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using SingularSystem.Authorization;
using SingularSystem.Controllers;
using Xunit;

namespace SingularSystem.Tests.Security
{
    public sealed class ClinicalControllerPolicyGuardTests
    {
        private static readonly Type[] BiopsychosocialControllers =
        {
            typeof(ReportsController),
            typeof(PsychologistReportsController),
            typeof(PsychopedagogueReportsController),
            typeof(SocialWorkerReportsController),
            typeof(PsychologistQuestionnairesController),
            typeof(PsychopedagogueQuestionnairesController),
            typeof(CARSQuestionnairesController),
            typeof(MCHATQuestionnairesController),
            typeof(CognitiveAssessmentsController),
            typeof(AdaptiveBehaviorScaleDIController),
            typeof(SnapIVQuestionnairesController)
        };

        [Fact]
        public void AllBiopsychosocialControllers_RequirePlanFeatureEmpresaOrPublico()
        {
            foreach (var controller in BiopsychosocialControllers)
            {
                var attr = controller.GetCustomAttribute<PlanFeatureAuthorizeAttribute>(inherit: true);
                Assert.True(attr != null, $"{controller.Name} deve possuir [PlanFeatureAuthorize].");
            }
        }

        [Theory]
        [InlineData(typeof(PsychologistReportsController))]
        [InlineData(typeof(PsychopedagogueReportsController))]
        [InlineData(typeof(SocialWorkerReportsController))]
        [InlineData(typeof(PsychologistQuestionnairesController))]
        [InlineData(typeof(PsychopedagogueQuestionnairesController))]
        [InlineData(typeof(CARSQuestionnairesController))]
        [InlineData(typeof(MCHATQuestionnairesController))]
        [InlineData(typeof(CognitiveAssessmentsController))]
        [InlineData(typeof(AdaptiveBehaviorScaleDIController))]
        [InlineData(typeof(SnapIVQuestionnairesController))]
        [InlineData(typeof(PortageController))]
        public void ClinicalControllers_BlockSecretaryAtClassLevel(Type controllerType)
        {
            var attr = controllerType.GetCustomAttribute<NoSecretaryAttribute>(inherit: true);
            Assert.True(attr != null, $"{controllerType.Name} deve possuir [NoSecretary].");
        }

        [Theory]
        [InlineData(typeof(PsychologistReportsController), "GetPsychologistReports")]
        [InlineData(typeof(PsychologistReportsController), "GetPsychologistReport")]
        [InlineData(typeof(PsychopedagogueReportsController), "GetPsychopedagogueReports")]
        [InlineData(typeof(PsychopedagogueReportsController), "GetPsychopedagogueReport")]
        [InlineData(typeof(SocialWorkerReportsController), "GetSocialWorkerReports")]
        [InlineData(typeof(SocialWorkerReportsController), "GetSocialWorkerReport")]
        public void BiopsychosocialReportReads_RequireClinicalReadAccessPolicy(Type controllerType, string methodName)
        {
            var method = controllerType.GetMethod(methodName);
            Assert.NotNull(method);

            var auth = method!.GetCustomAttribute<AuthorizeAttribute>(inherit: false);
            Assert.NotNull(auth);
            Assert.Equal("ClinicalReadAccess", auth!.Policy);
        }

        [Theory]
        [InlineData("CreateReport")]
        [InlineData("UpdateConclusions")]
        [InlineData("DeleteReport")]
        public void ReportsController_WriteActions_RequireClinicalWriteAccessPolicy(string methodName)
        {
            var method = typeof(ReportsController).GetMethod(methodName);
            Assert.NotNull(method);

            var auth = method!.GetCustomAttribute<AuthorizeAttribute>(inherit: false);
            Assert.NotNull(auth);
            Assert.Equal("ClinicalWriteAccess", auth!.Policy);
        }

        [Fact]
        public void ReportsController_SyncPendingReports_RequiresAdminOnly()
        {
            var method = typeof(ReportsController).GetMethod("SyncPendingReports");
            Assert.NotNull(method);

            var auth = method!.GetCustomAttribute<AuthorizeAttribute>(inherit: false);
            Assert.NotNull(auth);
            Assert.Equal("AdminOnly", auth!.Policy);
        }

        [Fact]
        public void ReportAEEController_RequiresReportAeeAccessPolicy()
        {
            var auth = typeof(ReportAEEController).GetCustomAttribute<AuthorizeAttribute>(inherit: false);
            Assert.NotNull(auth);
            Assert.Equal("ReportAeeAccess", auth!.Policy);
        }

        [Theory]
        [InlineData("ViewReportsAEEList")]
        [InlineData("DownloadReportsAEEList")]
        public void PDFController_ReportsAEE_RequireReportAeeAccessPolicy(string methodName)
        {
            var method = typeof(PDFController).GetMethod(methodName);
            Assert.NotNull(method);

            var auth = method!.GetCustomAttribute<AuthorizeAttribute>(inherit: false);
            Assert.NotNull(auth);
            Assert.Equal("ReportAeeAccess", auth!.Policy);
        }

        [Fact]
        public void StatisticsController_UpsertMunicipalityTotal_RequiresAuthorizedRoles()
        {
            var method = typeof(StatisticsController).GetMethod("UpsertMunicipalityTotal");
            Assert.NotNull(method);

            var auth = method!.GetCustomAttribute<AuthorizeAttribute>(inherit: false);
            Assert.NotNull(auth);
            var roles = (auth!.Roles ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .OrderBy(r => r)
                .ToArray();
            Assert.Equal(new[] { "Admin", "MunicipalManager", "Secretary" }, roles);
        }
    }
}
