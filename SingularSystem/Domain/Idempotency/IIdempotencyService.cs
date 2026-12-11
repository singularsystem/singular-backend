using System.Threading;
using System.Threading.Tasks;

namespace SingularSystem.Domain.Idempotency
{
    public enum IdempotencyOutcome
    {
        Reserved,
        Replay,
        BodyMismatch,
        InProgress
    }

    public sealed record IdempotencyReservation(
        IdempotencyOutcome Outcome,
        string? StoredResponseJson,
        int? StoredStatusCode);

    public interface IIdempotencyService
    {
        Task<IdempotencyReservation> TryReserveAsync(
            string key,
            string route,
            string actorUserId,
            string bodyJson,
            CancellationToken ct = default);

        Task CompleteAsync(
            string key,
            string route,
            string actorUserId,
            int statusCode,
            string responseJson,
            CancellationToken ct = default);

        Task ReleaseAsync(
            string key,
            string route,
            string actorUserId,
            CancellationToken ct = default);
    }
}
