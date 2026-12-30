using System;

namespace SingularSystem.Domain.Audit
{
    /// <summary>
    /// Registro imutável (insert-only) de eventos de segurança e acesso clínico (VULN-34, VULN-33).
    /// Nunca armazena senhas, tokens ou PII desnecessária.
    /// </summary>
    public class SecurityAuditEvent
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public string EventType { get; set; } = string.Empty;
        public string Outcome { get; set; } = "Success";
        public string? ActorUserId { get; set; }
        public string? ActorRole { get; set; }
        public string? TenantId { get; set; }
        public string? TargetEntityType { get; set; }
        public string? TargetEntityId { get; set; }
        public string? HttpMethod { get; set; }
        public string? Path { get; set; }
        public int? StatusCode { get; set; }
        public string? IpAddress { get; set; }
        public string? UserAgent { get; set; }
        public string? CorrelationId { get; set; }
        public string? DetailsJson { get; set; }
    }
}
