using System.Text.Json.Serialization;

namespace SingularSystem.DTOs.Statistics
{
    public class StatisticsResponse
    {
        public int TotalStudents { get; set; }
        public double TotalStudentsComparedToLastMonth { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalReports { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? TotalReportsComparedToLastMonth { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalCities { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalCitiesThisMonth { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? ReportCompletionPercentage { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? ReportCompletionPercentageComparedToLastMonth { get; set; }

        public int TotalStudentsLastMonth { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalReportsLast30Days { get; set; }

        public Dictionary<string, int> DistributionPerTypeOfDisability { get; set; } = new Dictionary<string, int>();

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int>? NumberOfReportsPerMonth { get; set; }

        public Dictionary<string, int> NumberOfStudentsPerMonth { get; set; } = new Dictionary<string, int>();

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int>? NumberOfTotalRegistrationsPerCities { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int>? NumberOfAEERegistrationsPerCities { get; set; }
    }
}
