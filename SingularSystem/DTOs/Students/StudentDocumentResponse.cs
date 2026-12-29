using SingularSystem.Extensions;
using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace SingularSystem.DTOs.Students
{
    public class StudentDocumentResponse
    {
        public Guid ID { get; set; }
        public string DocumentType { get; set; } = "";

        public bool IsSignable { get; set; }
        public string DocumentStatus { get; set; } = "";
        public bool IsSigned { get; set; }
        public bool IsSignedByCurrentUser { get; set; }
        public bool CanCurrentUserSign { get; set; }
        public string SignUrl { get; set; } = "";
        public string? DocumentToken { get; set; }
        public DateTime? SignedAt { get; set; }
        public string LocalSignedAt => SignedAt?.ToBrazilianTime().ToString("dd/MM/yyyy HH:mm", new CultureInfo("pt-BR")) ?? string.Empty;

        [Display(Name = "Data de Criação")]
        public DateTime CreatedAt { get; set; }
        public string LocalCreatedAt => CreatedAt.ToBrazilianTime().ToString("g");

        [Display(Name = "Última atualização")]
        public DateTime? UpdatedAt { get; set; }
        public string LocalUpdatedAt => UpdatedAt?.ToBrazilianTime().ToString("g") ?? string.Empty;

        [Display(Name = "Data de unificação")]
        public DateTime? UnifiedAt { get; set; }
        public string LocalUnifiedAt => UnifiedAt?.ToBrazilianTime().ToString("g") ?? string.Empty;
    }
}
