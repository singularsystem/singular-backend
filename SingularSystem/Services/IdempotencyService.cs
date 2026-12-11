using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Idempotency;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    public sealed class IdempotencyService : IIdempotencyService
    {
        private static readonly TimeSpan RetentionWindow = TimeSpan.FromHours(24);
        private static readonly TimeSpan AbandonedTimeout = TimeSpan.FromMinutes(2);

        private readonly AppDbContext _db;

        public IdempotencyService(AppDbContext db)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
        }

        public async Task<IdempotencyReservation> TryReserveAsync(
            string key,
            string route,
            string actorUserId,
            string bodyJson,
            CancellationToken ct = default)
        {
            var bodyHash = ComputeBodyHash(bodyJson);
            var now = DateTime.UtcNow;

            var existing = await _db.AdminIdempotencyKeys
                .FirstOrDefaultAsync(x => x.Key == key && x.Route == route && x.ActorUserId == actorUserId, ct);

            if (existing is not null)
            {
                if (now - existing.CreatedAtUtc > RetentionWindow)
                {
                    // Chave expirada (> 24h): remove para permitir nova reserva limpa
                    _db.AdminIdempotencyKeys.Remove(existing);
                    await _db.SaveChangesAsync(ct);
                }
                else
                {
                    return EvaluateExisting(existing, bodyHash, now, out var shouldReassume)
                        is var res && shouldReassume
                        ? await ReassumeAsync(existing, bodyHash, now, ct)
                        : res;
                }
            }

            var entity = new AdminIdempotencyKey
            {
                Id = Guid.NewGuid(),
                Key = key,
                Route = route,
                ActorUserId = actorUserId,
                BodyHash = bodyHash,
                State = "InProgress",
                CreatedAtUtc = now
            };

            _db.AdminIdempotencyKeys.Add(entity);

            try
            {
                await _db.SaveChangesAsync(ct);
                return new IdempotencyReservation(IdempotencyOutcome.Reserved, null, null);
            }
            catch (DbUpdateException ex) when (ProcessCheckoutEventJob.IsUniqueConstraintViolation(ex))
            {
                _db.ChangeTracker.Clear();

                var concurrent = await _db.AdminIdempotencyKeys
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Key == key && x.Route == route && x.ActorUserId == actorUserId, ct);

                if (concurrent is null)
                {
                    return new IdempotencyReservation(IdempotencyOutcome.InProgress, null, null);
                }

                return EvaluateExisting(concurrent, bodyHash, now, out _);
            }
        }

        public async Task CompleteAsync(
            string key,
            string route,
            string actorUserId,
            int statusCode,
            string responseJson,
            CancellationToken ct = default)
        {
            var existing = await _db.AdminIdempotencyKeys
                .FirstOrDefaultAsync(x => x.Key == key && x.Route == route && x.ActorUserId == actorUserId, ct);

            if (existing is null)
            {
                return;
            }

            existing.State = "Completed";
            existing.ResponseStatusCode = statusCode;
            existing.ResponseJson = responseJson;
            await _db.SaveChangesAsync(ct);
        }

        public async Task ReleaseAsync(
            string key,
            string route,
            string actorUserId,
            CancellationToken ct = default)
        {
            var existing = await _db.AdminIdempotencyKeys
                .FirstOrDefaultAsync(x => x.Key == key && x.Route == route && x.ActorUserId == actorUserId && x.State == "InProgress", ct);

            if (existing is not null)
            {
                _db.AdminIdempotencyKeys.Remove(existing);
                await _db.SaveChangesAsync(ct);
            }
        }

        private async Task<IdempotencyReservation> ReassumeAsync(
            AdminIdempotencyKey existing,
            string bodyHash,
            DateTime now,
            CancellationToken ct)
        {
            existing.BodyHash = bodyHash;
            existing.State = "InProgress";
            existing.ResponseStatusCode = null;
            existing.ResponseJson = null;
            existing.CreatedAtUtc = now;
            await _db.SaveChangesAsync(ct);
            return new IdempotencyReservation(IdempotencyOutcome.Reserved, null, null);
        }

        private static IdempotencyReservation EvaluateExisting(
            AdminIdempotencyKey existing,
            string bodyHash,
            DateTime now,
            out bool shouldReassume)
        {
            shouldReassume = false;

            if (existing.State == "Completed")
            {
                return string.Equals(existing.BodyHash, bodyHash, StringComparison.Ordinal)
                    ? new IdempotencyReservation(IdempotencyOutcome.Replay, existing.ResponseJson, existing.ResponseStatusCode)
                    : new IdempotencyReservation(IdempotencyOutcome.BodyMismatch, null, null);
            }

            // State == "InProgress"
            if (now - existing.CreatedAtUtc > AbandonedTimeout)
            {
                shouldReassume = true;
                return new IdempotencyReservation(IdempotencyOutcome.Reserved, null, null);
            }

            return new IdempotencyReservation(IdempotencyOutcome.InProgress, null, null);
        }

        public static string ComputeBodyHash(string? rawBody)
        {
            if (string.IsNullOrWhiteSpace(rawBody))
            {
                return Hashing.Sha256Hex("{}");
            }

            try
            {
                var node = JsonNode.Parse(rawBody);
                var canonical = node is null ? "{}" : CanonicalizeJson(node);
                return Hashing.Sha256Hex(canonical);
            }
            catch (JsonException)
            {
                return Hashing.Sha256Hex(rawBody.Trim());
            }
        }

        private static string CanonicalizeJson(JsonNode node)
        {
            if (node is JsonObject obj)
            {
                var sorted = new JsonObject();
                foreach (var kvp in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    sorted[kvp.Key] = kvp.Value is null ? null : JsonNode.Parse(CanonicalizeJson(kvp.Value));
                }
                return sorted.ToJsonString();
            }

            if (node is JsonArray arr)
            {
                var copy = new JsonArray();
                foreach (var item in arr)
                {
                    copy.Add(item is null ? null : JsonNode.Parse(CanonicalizeJson(item)));
                }
                return copy.ToJsonString();
            }

            return node.ToJsonString();
        }
    }
}
