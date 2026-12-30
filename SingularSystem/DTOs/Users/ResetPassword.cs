using System.ComponentModel.DataAnnotations;

namespace SingularSystem.DTOs.Users
{
    public class ResetPassword
    {
        [Required(ErrorMessage = "O identificador do usuário é obrigatório.")]
        public string ID { get; set; } = string.Empty;

        public string? CurrentPassword { get; set; }

        [Required(ErrorMessage = "A nova senha é obrigatória.")]
        [MinLength(8, ErrorMessage = "A nova senha deve ter pelo menos 8 caracteres.")]
        public string NewPassword { get; set; } = string.Empty;

        [Required(ErrorMessage = "A confirmação da nova senha é obrigatória.")]
        [Compare(nameof(NewPassword), ErrorMessage = "As senhas não coincidem.")]
        public string ConfirmNewPassword { get; set; } = string.Empty;
    }
}
