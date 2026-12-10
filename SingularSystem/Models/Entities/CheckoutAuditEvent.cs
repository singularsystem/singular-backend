using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SingularSystem.Models.Entities
{
    /// <summary>
    /// Registro imutável (insert-only) da trilha de auditoria de eventos de checkout (Req 8, Req 10).
    /// Não há operações de atualização ou exclusão expostas sobre esta tabela.
    /// O corpo bruto é armazenado cifrado em repouso via ASP.NET Core DataProtection (<see cref="EncryptedPayload"/>).
    /// </summary>
    public class CheckoutAuditEvent
    {
        public const string ResultAceito = "aceito";
        public const string ResultRejeitado = "rejeitado";
        public const string ResultDuplicado = "duplicado";
        public const string ResultNaoMapeado = "nao-mapeado";

        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }

        [Required]
        public DateTime ReceivedAtUtc { get; set; } = DateTime.UtcNow;

        [Required]
        [MaxLength(50)]
        public string Gateway { get; set; } = string.Empty;

        [Required]
        [MaxLength(255)]
        public string ExternalOrderId { get; set; } = string.Empty;

        [Required]
        [MaxLength(50)]
        public string EventType { get; set; } = string.Empty;

        [MaxLength(64)]
        public string? SourceIp { get; set; }

        /// <summary>
        /// Conjunto fechado: "aceito" | "rejeitado" | "duplicado" | "nao-mapeado" (Req 10.1).
        /// </summary>
        [Required]
        [MaxLength(20)]
        public string Result { get; set; } = string.Empty;

        /// <summary>
        /// Corpo bruto cifrado em repouso via IDataProtector com purpose "CheckoutAudit.Payload" (Req 8.3, 10.4).
        /// </summary>
        [Required]
        public byte[] EncryptedPayload { get; set; } = Array.Empty<byte>();

        [MaxLength(100)]
        public string? HangfireJobId { get; set; }

        public DateTime? ProcessedAtUtc { get; set; }

        [MaxLength(2000)]
        public string? FailureReason { get; set; }
    }
}
