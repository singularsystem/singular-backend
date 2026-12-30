using System;
using System.ComponentModel.DataAnnotations;

namespace SingularSystem.Domain.Privacy
{
    public sealed class GuardianConsentRecord
    {
        [Key]
        public Guid Id { get; set; } = Guid.NewGuid();

        public Guid StudentId { get; set; }

        [MaxLength(64)]
        public string? TenantId { get; set; }

        [Required]
        [MaxLength(64)]
        public string LegalBasis { get; set; } = "GuardianConsent_Art14";

        [Required]
        [MaxLength(200)]
        public string GuardianName { get; set; } = string.Empty;

        [Required]
        [MaxLength(64)]
        public string GuardianRelationship { get; set; } = string.Empty;

        [Required]
        [MaxLength(128)]
        public string GuardianDocumentHash { get; set; } = string.Empty;

        [Required]
        [MaxLength(32)]
        public string ConsentTermVersion { get; set; } = "1";

        public DateTime GrantedAtUtc { get; set; } = DateTime.UtcNow;

        public DateTime? RevokedAtUtc { get; set; }

        [MaxLength(500)]
        public string? RevocationReason { get; set; }

        public Guid? EvidenceAttachmentId { get; set; }

        [Required]
        [MaxLength(64)]
        public string RecordedByUserId { get; set; } = string.Empty;

        [MaxLength(64)]
        public string? RecordedFromIp { get; set; }
    }
}
