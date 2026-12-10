using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.DTOs.Reports;
using SingularSystem.DTOs.Statistics;
using Xunit;

namespace SingularSystem.Tests.Dashboard
{
    public sealed class DashboardSerializationPropertyTests
    {
        private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

        // Feature: modulo-3-3b-dashboard-por-plano, Property 13: A serialização omite nulos e preserva zeros
        // Validates: Requirements 8.9
        [Property(MaxTest = 100)]
        public Property Serialization_Omits_Nulls_And_Preserves_Zeros(
            int totalStudents,
            int? totalReports,
            int? totalSchools,
            int? psychologistFinished,
            int? socialWorkerSigned,
            bool includeEmptyReportsPerMonth,
            bool includeEmptyProfessionals,
            bool includeEmptySchoolsMap,
            int? statsTotalReports,
            int? statsTotalCities,
            NormalFloat? statsCompletionPctGen,
            bool includeEmptyReportsPerCities)
        {
            double? statsCompletionPct = statsCompletionPctGen?.Get;
            var dash = new DashboardSummaryResponse
            {
                TotalStudents = totalStudents,
                TotalReports = totalReports,
                TotalSchools = totalSchools,
                PsychologistFinished = psychologistFinished,
                SocialWorkerSigned = socialWorkerSigned,
                NumberOfReportsPerMonth = includeEmptyReportsPerMonth ? new Dictionary<string, int>() : null,
                NumberOfProfessionalsPerArea = includeEmptyProfessionals ? new Dictionary<string, int>() : null,
                NumberOfStudentsPerSchool = includeEmptySchoolsMap ? new Dictionary<string, int>() : null,
                Reports = totalReports.HasValue ? new List<ReportResponse>() : null,
                TenantOwnerName = totalSchools.HasValue ? null : "Titular Teste"
            };

            var dashObj = JsonNode.Parse(JsonSerializer.Serialize(dash, WebJsonOptions))!.AsObject();

            bool dashOk =
                dashObj.ContainsKey("totalStudents") &&
                dashObj["totalStudents"]!.GetValue<int>() == totalStudents &&
                dashObj.ContainsKey("distributionPerGenre") &&
                dashObj.ContainsKey("totalReports") == totalReports.HasValue &&
                (!totalReports.HasValue || dashObj["totalReports"]!.GetValue<int>() == totalReports.Value) &&
                dashObj.ContainsKey("totalSchools") == totalSchools.HasValue &&
                (!totalSchools.HasValue || dashObj["totalSchools"]!.GetValue<int>() == totalSchools.Value) &&
                dashObj.ContainsKey("psychologistFinished") == psychologistFinished.HasValue &&
                dashObj.ContainsKey("socialWorkerSigned") == socialWorkerSigned.HasValue &&
                dashObj.ContainsKey("numberOfReportsPerMonth") == includeEmptyReportsPerMonth &&
                dashObj.ContainsKey("numberOfProfessionalsPerArea") == includeEmptyProfessionals &&
                dashObj.ContainsKey("numberOfStudentsPerSchool") == includeEmptySchoolsMap &&
                dashObj.ContainsKey("reports") == totalReports.HasValue &&
                dashObj.ContainsKey("tenantOwnerName") == !totalSchools.HasValue;

            var stats = new StatisticsResponse
            {
                TotalStudents = totalStudents,
                TotalReports = statsTotalReports,
                TotalCities = statsTotalCities,
                ReportCompletionPercentage = statsCompletionPct,
                NumberOfTotalRegistrationsPerCities = includeEmptyReportsPerCities ? new Dictionary<string, int>() : null
            };

            var statsObj = JsonNode.Parse(JsonSerializer.Serialize(stats, WebJsonOptions))!.AsObject();

            bool statsOk =
                statsObj.ContainsKey("totalStudents") &&
                statsObj["totalStudents"]!.GetValue<int>() == totalStudents &&
                statsObj.ContainsKey("distributionPerTypeOfDisability") &&
                statsObj.ContainsKey("totalReports") == statsTotalReports.HasValue &&
                (!statsTotalReports.HasValue || statsObj["totalReports"]!.GetValue<int>() == statsTotalReports.Value) &&
                statsObj.ContainsKey("totalCities") == statsTotalCities.HasValue &&
                (!statsTotalCities.HasValue || statsObj["totalCities"]!.GetValue<int>() == statsTotalCities.Value) &&
                statsObj.ContainsKey("reportCompletionPercentage") == statsCompletionPct.HasValue &&
                statsObj.ContainsKey("numberOfTotalRegistrationsPerCities") == includeEmptyReportsPerCities;

            return (dashOk && statsOk).ToProperty();
        }
    }
}
