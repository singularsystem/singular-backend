using System.Threading;
using System.Threading.Tasks;

namespace SingularSystem.Domain.Audit
{
    public sealed record SecurityAuditEntry(
        string EventType,
        string Outcome = "Success",
        string? ActorUserId = null,
        string? ActorRole = null,
        string? TenantId = null,
        string? TargetEntityType = null,
        string? TargetEntityId = null,
        string? HttpMethod = null,
        string? Path = null,
        int? StatusCode = null,
        string? IpAddress = null,
        string? UserAgent = null,
        string? CorrelationId = null,
        string? DetailsJson = null);

    public interface ISecurityAuditLogger
    {
        Task LogAsync(SecurityAuditEntry entry, CancellationToken ct = default);
    }
}
