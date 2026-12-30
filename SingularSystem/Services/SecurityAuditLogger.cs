using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SingularSystem.Domain.Audit;
using SingularSystem.Models.Entities;
using SingularSystem.Security;

namespace SingularSystem.Services
{
    public sealed class SecurityAuditLogger : ISecurityAuditLogger
    {
        private readonly AppDbContext _db;
        private readonly ILogger<SecurityAuditLogger> _logger;

        public SecurityAuditLogger(AppDbContext db, ILogger<SecurityAuditLogger> logger)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task LogAsync(SecurityAuditEntry entry, CancellationToken ct = default)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.EventType))
            {
                return;
            }

            try
            {
                var record = new SecurityAuditEvent
                {
                    Id = Guid.NewGuid(),
                    TimestampUtc = DateTime.UtcNow,
                    EventType = TruncateSanitized(entry.EventType, 64) ?? "Unknown",
                    Outcome = TruncateSanitized(entry.Outcome, 32) ?? "Success",
                    ActorUserId = TruncateSanitized(entry.ActorUserId, 64),
                    ActorRole = TruncateSanitized(entry.ActorRole, 64),
                    TenantId = TruncateSanitized(entry.TenantId, 64),
                    TargetEntityType = TruncateSanitized(entry.TargetEntityType, 64),
                    TargetEntityId = TruncateSanitized(entry.TargetEntityId, 128),
                    HttpMethod = TruncateSanitized(entry.HttpMethod, 16),
                    Path = TruncateSanitized(entry.Path, 256),
                    StatusCode = entry.StatusCode,
                    IpAddress = TruncateSanitized(entry.IpAddress, 64),
                    UserAgent = TruncateSanitized(entry.UserAgent, 256),
                    CorrelationId = TruncateSanitized(entry.CorrelationId, 64),
                    DetailsJson = TruncateSanitized(entry.DetailsJson, 2000)
                };

                _db.SecurityAuditEvents.Add(record);
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                LogSanitizer.LogSanitizedException(_logger, $"SecurityAuditLogger:{entry.EventType}", ex);
            }
        }

        private static string? TruncateSanitized(string? value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var sanitized = LogSanitizer.Sanitize(value).Trim();
            if (sanitized.Length == 0)
            {
                return null;
            }

            return sanitized.Length <= maxLength ? sanitized : sanitized[..maxLength];
        }
    }
}
