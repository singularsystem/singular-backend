namespace SingularSystem.Domain.Statistics
{
    public enum ProfessionalArea
    {
        Psychologist,
        Psychopedagogue,
        SocialWork
    }

    public interface IDashboardTenantReader
    {
        Task<IReadOnlyDictionary<ProfessionalArea, int>> GetActiveAreaCountsAsync(string tenantId, string? sex);
        Task<string?> GetOwnerFullNameAsync(string tenantId);
    }
}
