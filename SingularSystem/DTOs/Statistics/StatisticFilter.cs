namespace SingularSystem.DTOs.Statistics
{
    public class StatisticFilter
    {
        public string? Sex { get; set; }
        public string? City { get; set; }
        public Guid? SchoolID { get; set; }
        public string? Year { get; set; }
        public string? AgeGroup { get; set; }
        public string? RegistrationType { get; set; }
        public string? Disability { get; set; }
        public string? State { get; set; }

        public StatisticFilter CloneWith(string? state, string? city, Guid? schoolId) => new()
        {
            Sex = Sex,
            City = city,
            SchoolID = schoolId,
            Year = Year,
            AgeGroup = AgeGroup,
            RegistrationType = RegistrationType,
            Disability = Disability,
            State = state
        };
    }
}
