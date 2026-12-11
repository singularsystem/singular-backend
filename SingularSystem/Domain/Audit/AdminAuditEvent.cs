using System;

namespace SingularSystem.Domain.Audit
{
    public class AdminAuditEvent
    {
        public Guid Id { get; set; }
        public DateTime OccurredAtUtc { get; set; }
        public string ActorUserId { get; set; } = string.Empty;
        public string ActorEmail { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string? BeforeJson { get; set; }
        public string? AfterJson { get; set; }
        public string Reason { get; set; } = string.Empty;
        public string CorrelationId { get; set; } = string.Empty;
    }
}
