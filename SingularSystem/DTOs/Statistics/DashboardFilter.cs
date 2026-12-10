namespace SingularSystem.DTOs.Statistics
{
    public class DashboardFilter
    {
        public string? Sex { get; set; }
        public string? State { get; set; }
        public string? City { get; set; }
        public Guid? SchoolID { get; set; }
        public int? MinimalAge { get; set; }
        public int? MaximumAge { get; set; }
        public string? RegistrationType { get; set; }
        public string? Disability { get; set; }
        public int? Month { get; set; }
        public int? Year { get; set; }

        public DashboardFilter CloneWith(string? state, string? city, Guid? schoolId) => new()
        {
            Sex = Sex,
            State = state,
            City = city,
            SchoolID = schoolId,
            MinimalAge = MinimalAge,
            MaximumAge = MaximumAge,
            RegistrationType = RegistrationType,
            Disability = Disability,
            Month = Month,
            Year = Year
        };
    }
}
