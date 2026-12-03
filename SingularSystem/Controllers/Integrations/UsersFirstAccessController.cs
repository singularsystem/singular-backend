using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;

namespace SingularSystem.Controllers
{
    public sealed class ResendFirstAccessRequest
    {
        public string? Email { get; set; }
        public string? UserId { get; set; }
    }

    public sealed class CompleteFirstAccessRequest
    {
        public string Email { get; set; } = string.Empty;
        public string Token { get; set; } = string.Empty;
        public string NewPassword { get; set; } = string.Empty;
    }

    /// <summary>
    /// Endpoints de primeiro acesso e reenvio de token de definição de senha do Módulo 4
    /// (Req 5.4, 5.5, 5.7, 5.8, Task 7.4).
    /// </summary>
    [Route("api/v1/users")]
    [ApiController]
    public sealed class UsersFirstAccessController : ControllerBase
    {
        private readonly IProvisioningService _provisioningService;
        private readonly UserManager<ApplicationUser> _userManager;

        public UsersFirstAccessController(
            IProvisioningService provisioningService,
            UserManager<ApplicationUser> userManager)
        {
            _provisioningService = provisioningService ?? throw new ArgumentNullException(nameof(provisioningService));
            _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
        }

        /// <summary>
        /// Reenvia o e-mail de primeiro acesso com novo token de uso único (validade configurável, default 24h)
        /// reutilizando os dados de provisionamento já commitados, sem reexecutar o Fluxo 1 (Req 5.5, 5.8).
        /// Restrito à própria conta autenticada ou a um administrador.
        /// </summary>
        [HttpPost("resend-first-access")]
        [Authorize]
        public async Task<IActionResult> ResendFirstAccess(
            [FromBody] ResendFirstAccessRequest? request,
            CancellationToken cancellationToken)
        {
            var callerId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var callerEmail = User.FindFirstValue(ClaimTypes.Email);
            var isAdmin = User.IsInRole("Admin");

            if (string.IsNullOrWhiteSpace(callerId))
            {
                return Unauthorized(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Usuário não autenticado."
                });
            }

            var requestedTarget = !string.IsNullOrWhiteSpace(request?.UserId)
                ? request!.UserId!.Trim()
                : (!string.IsNullOrWhiteSpace(request?.Email)
                    ? request!.Email!.Trim()
                    : callerId);

            if (!isAdmin)
            {
                var matchesSelfId = string.Equals(requestedTarget, callerId, StringComparison.OrdinalIgnoreCase);
                var matchesSelfEmail = !string.IsNullOrWhiteSpace(callerEmail)
                    && string.Equals(requestedTarget, callerEmail, StringComparison.OrdinalIgnoreCase);

                if (!matchesSelfId && !matchesSelfEmail)
                {
                    return Forbid();
                }
            }

            var (found, error) = await _provisioningService.ResendFirstAccessAsync(requestedTarget, cancellationToken);
            if (!found)
            {
                return NotFound(new ApiResponse<object>
                {
                    Success = false,
                    Message = error ?? "Conta não encontrada."
                });
            }

            return Ok(new ApiResponse<object>
            {
                Success = true,
                Message = "Novo e-mail de primeiro acesso enfileirado com sucesso."
            });
        }

        /// <summary>
        /// Conclui a definição de senha no primeiro acesso usando o token de uso único enviado por e-mail
        /// (Req 5.4, 5.5, 5.7). Invalida imediatamente o token após sucesso via atualização do SecurityStamp.
        /// </summary>
        [HttpPost("complete-first-access")]
        [AllowAnonymous]
        public async Task<IActionResult> CompleteFirstAccess([FromBody] CompleteFirstAccessRequest request)
        {
            if (request is null ||
                string.IsNullOrWhiteSpace(request.Email) ||
                string.IsNullOrWhiteSpace(request.Token) ||
                string.IsNullOrWhiteSpace(request.NewPassword))
            {
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Informe e-mail, token de primeiro acesso e nova senha.",
                    Data = new { canResend = true }
                });
            }

            var user = await _userManager.FindByEmailAsync(request.Email.Trim());
            if (user is null || !user.IsActive)
            {
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Token de primeiro acesso inválido, expirado ou já utilizado. Solicite um novo link.",
                    Data = new { canResend = true }
                });
            }

            var resetResult = await _userManager.ResetPasswordAsync(user, request.Token, request.NewPassword);
            if (!resetResult.Succeeded)
            {
                var isInvalidToken = resetResult.Errors.Any(e =>
                    string.Equals(e.Code, "InvalidToken", StringComparison.OrdinalIgnoreCase));

                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = isInvalidToken
                        ? "Token de primeiro acesso expirado, inválido ou já utilizado. Solicite o reenvio de um novo link."
                        : string.Join("; ", resetResult.Errors.Select(e => e.Description)),
                    Data = new { canResend = true, expiredOrInvalidToken = isInvalidToken }
                });
            }

            user.MustChangePassword = false;
            user.UpdatedAt = DateTime.UtcNow;
            await _userManager.UpdateAsync(user);

            // Invalida definitivamente qualquer reutilização do token anterior
            await _userManager.UpdateSecurityStampAsync(user);

            return Ok(new ApiResponse<object>
            {
                Success = true,
                Message = "Senha definida com sucesso. Você já pode autenticar-se e acessar seu plano ativo.",
                Data = new { userId = user.Id, authenticatedRequired = true }
            });
        }
    }
}
