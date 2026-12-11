using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Audit;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    public sealed class AdminAuditService : IAdminAuditService
    {
        private static readonly HashSet<string> SensitiveFieldNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "password",
            "passwordhash",
            "token",
            "securitystamp",
            "firstaccesstoken"
        };

        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private readonly AppDbContext _db;

        public AdminAuditService(AppDbContext db)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
        }

        public void Append(
            string actorUserId,
            string actorEmail,
            string tenantId,
            string action,
            object? before,
            object? after,
            string reason,
            string correlationId)
        {
            var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "(não informado)" : reason.Trim();
            if (normalizedReason.Length > 500)
            {
                normalizedReason = normalizedReason[..500];
            }

            var entity = new AdminAuditEvent
            {
                Id = Guid.NewGuid(),
                OccurredAtUtc = DateTime.UtcNow,
                ActorUserId = actorUserId ?? string.Empty,
                ActorEmail = actorEmail ?? string.Empty,
                TenantId = tenantId ?? string.Empty,
                Action = action ?? string.Empty,
                BeforeJson = SerializeAndRedact(before),
                AfterJson = SerializeAndRedact(after),
                Reason = normalizedReason,
                CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId
            };

            _db.AdminAuditEvents.Add(entity);
        }

        public async Task AppendAndSaveAsync(
            string actorUserId,
            string actorEmail,
            string tenantId,
            string action,
            object? before,
            object? after,
            string? reason,
            string correlationId,
            CancellationToken ct = default)
        {
            Append(
                actorUserId,
                actorEmail,
                tenantId,
                action,
                before,
                after,
                reason ?? "(não informado)",
                correlationId);

            await _db.SaveChangesAsync(ct);
        }

        public async Task<(IReadOnlyList<AdminAuditEventDto> Items, int Total)> QueryAsync(
            string? tenantId,
            string? actorUserId,
            string? action,
            DateTime? fromUtc,
            DateTime? toUtc,
            int page,
            int pageSize,
            CancellationToken ct = default)
        {
            var safePage = Math.Max(1, page);
            var safePageSize = Math.Clamp(pageSize, 1, 50);

            IQueryable<AdminAuditEvent> query = _db.AdminAuditEvents.AsNoTracking();

            if (!string.IsNullOrWhiteSpace(tenantId))
            {
                var t = tenantId.Trim();
                query = query.Where(e => e.TenantId == t);
            }

            if (!string.IsNullOrWhiteSpace(actorUserId))
            {
                var a = actorUserId.Trim();
                query = query.Where(e => e.ActorUserId == a);
            }

            if (!string.IsNullOrWhiteSpace(action))
            {
                var act = action.Trim();
                query = query.Where(e => e.Action == act);
            }

            if (fromUtc.HasValue)
            {
                query = query.Where(e => e.OccurredAtUtc >= fromUtc.Value);
            }

            if (toUtc.HasValue)
            {
                query = query.Where(e => e.OccurredAtUtc <= toUtc.Value);
            }

            var total = await query.CountAsync(ct);

            var rows = await query
                .OrderByDescending(e => e.OccurredAtUtc)
                .ThenByDescending(e => e.Id)
                .Skip((safePage - 1) * safePageSize)
                .Take(safePageSize)
                .Select(e => new AdminAuditEventDto(
                    e.Id,
                    e.OccurredAtUtc,
                    e.ActorUserId,
                    e.ActorEmail,
                    e.TenantId,
                    e.Action,
                    e.BeforeJson,
                    e.AfterJson,
                    e.Reason,
                    e.CorrelationId))
                .ToListAsync(ct);

            return (rows, total);
        }

        public async Task<IReadOnlyList<AdminAuditEventDto>> GetRecentForTenantAsync(
            string tenantId,
            int take,
            CancellationToken ct = default)
        {
            var safeTake = Math.Clamp(take, 1, 50);

            return await _db.AdminAuditEvents
                .AsNoTracking()
                .Where(e => e.TenantId == tenantId)
                .OrderByDescending(e => e.OccurredAtUtc)
                .ThenByDescending(e => e.Id)
                .Take(safeTake)
                .Select(e => new AdminAuditEventDto(
                    e.Id,
                    e.OccurredAtUtc,
                    e.ActorUserId,
                    e.ActorEmail,
                    e.TenantId,
                    e.Action,
                    e.BeforeJson,
                    e.AfterJson,
                    e.Reason,
                    e.CorrelationId))
                .ToListAsync(ct);
        }

        public static string? SerializeAndRedact(object? value)
        {
            if (value is null)
            {
                return null;
            }

            JsonNode? node;
            if (value is JsonNode existingNode)
            {
                node = existingNode.DeepClone();
            }
            else if (value is string raw)
            {
                try
                {
                    node = JsonNode.Parse(raw);
                }
                catch (JsonException)
                {
                    return raw;
                }
            }
            else
            {
                node = JsonSerializer.SerializeToNode(value, SerializerOptions);
            }

            if (node is null)
            {
                return null;
            }

            RedactSensitiveFields(node);
            return node.ToJsonString();
        }

        public static void RedactSensitiveFields(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                var keysToRemove = obj
                    .Select(kvp => kvp.Key)
                    .Where(k => SensitiveFieldNames.Contains(k))
                    .ToList();

                foreach (var key in keysToRemove)
                {
                    obj.Remove(key);
                }

                foreach (var kvp in obj)
                {
                    RedactSensitiveFields(kvp.Value);
                }
            }
            else if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    RedactSensitiveFields(item);
                }
            }
        }
    }
}
