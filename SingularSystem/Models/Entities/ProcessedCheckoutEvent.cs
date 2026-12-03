using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SingularSystem.Models.Entities
{
    /// <summary>
    /// Registro de idempotência transacional exclusivo para eventos de checkout (Req 3.1, 3.6, 3.7, ADR-005).
    /// Totalmente isolado de <see cref="ProcessedWebhookEvent"/> (assinatura NeckSign): tabela distinta,
    /// <see cref="Gateway"/> como string livre (sem compartilhar enum) e índice único próprio
    /// sobre <c>(Gateway, ExternalOrderId, EventType)</c>.
    /// </summary>
    public class ProcessedCheckoutEvent
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }

        [Required]
        [MaxLength(50)]
        public string Gateway { get; set; } = "Kiwify";

        [Required]
        [MaxLength(255)]
        public string ExternalOrderId { get; set; } = string.Empty;

        [Required]
        [MaxLength(50)]
        public string EventType { get; set; } = string.Empty;

        [Required]
        public DateTime ProcessedAtUtc { get; set; } = DateTime.UtcNow;

        [MaxLength(100)]
        public string? HangfireJobId { get; set; }

        [MaxLength(450)]
        public string? TenantId { get; set; }

        [MaxLength(450)]
        public string? ProvisionedUserId { get; set; }
    }
}
