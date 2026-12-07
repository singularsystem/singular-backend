using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using SingularSystem.Domain.Plans.Enums;

namespace SingularSystem.Models.Entities
{
    /// <summary>
    /// Mapeamento configurável entre o identificador de produto do gateway (ex.: Kiwify <c>product_id</c>)
    /// e o plano/cotas/role da Singular System (Req 4.9, 4.10, 9.3).
    /// Permite criar novos produtos no Kiwify sem redeploy do backend.
    /// </summary>
    public class CheckoutProductPlanMap
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }

        [Required]
        [MaxLength(50)]
        public string Gateway { get; set; } = "Kiwify";

        [Required]
        [MaxLength(255)]
        public string ProductId { get; set; } = string.Empty;

        [Required]
        public PlanType PlanType { get; set; }

        /// <summary>
        /// Cota de alunos/documentos: Standard = 5; Golden/Empresa = 0 (ilimitado).
        /// </summary>
        public int QuotaDocuments { get; set; }

        /// <summary>
        /// Fallback de MaxUsers para plano Empresa caso o payload do webhook não traga o valor contratado.
        /// Para Standard/Golden: 0.
        /// </summary>
        public int? DefaultMaxUsers { get; set; }

        /// <summary>
        /// Role(s) provisionada(s), separadas por vírgula quando múltiplas:
        /// "AutonomousProfessional,Teacher" (Standard/Golden) ou "SchoolAdmin" (Empresa).
        /// </summary>
        [Required]
        [MaxLength(100)]
        public string Role { get; set; } = string.Empty;

        /// <summary>
        /// Duração do período em meses para cálculo de <c>PlanSubscription.EndDate</c> (default: 1 mês).
        /// </summary>
        public int PeriodMonths { get; set; } = 1;
    }

    public static class CheckoutProductPlanMapExtensions
    {
        public static IReadOnlyList<string> GetRoles(this CheckoutProductPlanMap map)
        {
            if (map is null || string.IsNullOrWhiteSpace(map.Role))
            {
                return Array.Empty<string>();
            }

            return map.Role.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }
}
