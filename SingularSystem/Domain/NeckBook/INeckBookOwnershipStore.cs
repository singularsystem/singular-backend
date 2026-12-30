namespace SingularSystem.Domain.NeckBook
{
    public sealed record NeckBookOwnershipRecord(
        string UserId,
        string? TenantId,
        string? State,
        string? City);

    public interface INeckBookOwnershipStore
    {
        void Register(string identifier, NeckBookOwnershipRecord owner);
        NeckBookOwnershipRecord? GetOwner(string identifier);
    }
}
