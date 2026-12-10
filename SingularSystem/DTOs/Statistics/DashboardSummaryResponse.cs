using System.Text.Json.Serialization;
using SingularSystem.DTOs.Reports;

namespace SingularSystem.DTOs.Statistics
{
    public class DashboardSummaryResponse
    {
        public int TotalStudents { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalReports { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalSchools { get; set; }

        public int TotalPAEEs { get; set; }
        public int TotalPEIsCompleted { get; set; }
        public int TotalPAEEsCompleted { get; set; }
        public int TotalCaseStudies { get; set; }
        public int TotalCaseStudiesCompleted { get; set; }
        public int TotalProcessesInProgress { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalBiopsychosocialReportsCompleted { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalBiopsychosocialReportsInProgress { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalBiopsychosocialReportsPendingSignature { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? PsychologistFinished { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? PsychologistInProgress { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? PsychologistSigned { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? PsychopedagogueFinished { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? PsychopedagogueInProgress { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? PsychopedagogueSigned { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? SocialWorkerFinished { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? SocialWorkerInProgress { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? SocialWorkerSigned { get; set; }

        public int TotalPAEEsLast30Days { get; set; }
        public int TotalPEIsLast30Days { get; set; }
        public int TotalStudentsLastMonth { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalReportsLast30Days { get; set; }

        public Dictionary<string, int> DistributionPerGenre { get; set; } = new Dictionary<string, int>();
        public Dictionary<string, int> TypeOfRegistration { get; set; } = new Dictionary<string, int>();
        public Dictionary<string, int> TypeOfDisability { get; set; } = new Dictionary<string, int>();
        public Dictionary<string, int> StudentsByAge { get; set; } = new Dictionary<string, int>();

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int>? NumberOfStudentsPerSchool { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int>? NumberOfStudentsPerCity { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int>? NumberOfConfiguredTotalStudentsPerCity { get; set; }

        public Dictionary<string, int> NumberOfTotalRegistrationsPerMonth { get; set; } = new Dictionary<string, int>();
        public Dictionary<string, int> NumberOfAEERegistrationsPerMonth { get; set; } = new Dictionary<string, int>();

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int>? NumberOfReportsPerMonth { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int>? NumberOfProfessionalsPerArea { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalConfiguredStudentsAcrossCities { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? SelectedCityRegisteredStudents { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? SelectedCityConfiguredStudents { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? SelectedCityCoveragePercentage { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ICollection<ReportResponse>? Reports { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? TenantOwnerName { get; set; }
    }
}
