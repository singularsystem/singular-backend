using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;

namespace SingularSystem.Controllers.Integrations
{
    public sealed class ForgotPasswordRequest
    {
        public string? Email { get; set; }
    }

    public sealed class ResetPasswordWithTokenRequest
    {
        public string Email { get; set; } = string.Empty;
        public string Token { get; set; } = string.Empty;
        public string NewPassword { get; set; } = string.Empty;
    }

    /// <summary>
    /// Endpoints públicos de "Esqueci minha senha" e redefinição com token (Req 9.1–9.15).
    /// Localizado em Controllers/Integrations conforme convenção de rotas públicas.
    /// </summary>
    [Route("api/v1/users")]
    [ApiController]
    public sealed class PasswordResetController : ControllerBase
    {
        public const string ForgotPasswordFixedMessage =
            "Se existir uma conta ativa para este e-mail, enviaremos um link para redefinir sua senha.";

        private readonly IEmailRateLimiter _emailRateLimiter;
        private readonly IBackgroundJobClient _backgroundJobs;
        private readonly ILogger<PasswordResetController> _logger;

        public PasswordResetController(
            IEmailRateLimiter emailRateLimiter,
            IBackgroundJobClient backgroundJobs,
            ILogger<PasswordResetController>? logger = null)
        {
            _emailRateLimiter = emailRateLimiter ?? throw new ArgumentNullException(nameof(emailRateLimiter));
            _backgroundJobs = backgroundJobs ?? throw new ArgumentNullException(nameof(backgroundJobs));
            _logger = logger ?? NullLogger<PasswordResetController>.Instance;
        }

        /// <summary>
        /// Pedido público de redefinição de senha (Req 9.1–9.8).
        /// Nunca consulta UserManager nem DbContext na requisição: valida, aplica rate-limit por e-mail,
        /// enfileira exatamente 1 execução de <see cref="IPublicAccountEmailJob"/> e devolve 200 fixo.
        /// </summary>
        [HttpPost("forgot-password")]
        [AllowAnonymous]
        [EnableRateLimiting("public-account-email")]
        public IActionResult ForgotPassword([FromBody] ForgotPasswordRequest? request)
        {
            var requestId = LogSanitizer.Sanitize(HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N"));

            if (!PublicAccountEmailValidator.TryValidateAndNormalize(request?.Email, out var normalizedEmail))
            {
                _logger.LogInformation(
                    "ForgotPassword: Outcome=invalido RequestId={RequestId}",
                    requestId);

                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Informe um endereço de e-mail válido com no máximo 254 caracteres."
                });
            }

            if (!_emailRateLimiter.TryAcquire(normalizedEmail, out var retryAfter))
            {
                var seconds = Math.Clamp((int)Math.Ceiling(retryAfter.TotalSeconds), 1, 3600);
                if (Response is not null)
                {
                    Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                }

                _logger.LogWarning(
                    "ForgotPassword: Outcome=limitado RequestId={RequestId}",
                    requestId);

                return StatusCode(StatusCodes.Status429TooManyRequests, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Muitas solicitações para este e-mail. Aguarde antes de tentar novamente."
                });
            }

            _backgroundJobs.Enqueue<IPublicAccountEmailJob>(job =>
                job.ExecuteAsync(normalizedEmail, PublicAccountEmailType.PasswordReset, CancellationToken.None));

            _logger.LogInformation(
                "ForgotPassword: Outcome=enfileirado RequestId={RequestId}",
                requestId);

            return Ok(new ApiResponse<object>
            {
                Success = true,
                Message = ForgotPasswordFixedMessage
            });
        }

        /// <summary>
        /// Conclui a redefinição de senha usando o token de uso único (Req 9.9–9.15).
        /// </summary>
        [HttpPost("reset-password-with-token")]
        [AllowAnonymous]
        [EnableRateLimiting("auth-token-submit")]
        public async Task<IActionResult> ResetPasswordWithToken(
            [FromBody] ResetPasswordWithTokenRequest? request,
            [FromServices] UserManager<ApplicationUser> userManager)
        {
            var requestId = LogSanitizer.Sanitize(HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N"));

            if (request is null ||
                string.IsNullOrWhiteSpace(request.Email) ||
                string.IsNullOrWhiteSpace(request.Token) ||
                string.IsNullOrWhiteSpace(request.NewPassword))
            {
                _logger.LogInformation(
                    "ResetPasswordWithToken: Outcome=invalido RequestId={RequestId}",
                    requestId);

                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Informe e-mail, token de redefinição e nova senha."
                });
            }

            var user = await userManager.FindByEmailAsync(request.Email.Trim());
            if (user is null || !user.IsActive)
            {
                _logger.LogInformation(
                    "ResetPasswordWithToken: Outcome=token_invalido RequestId={RequestId}",
                    requestId);

                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Link de redefinição inválido, expirado ou já utilizado. Solicite um novo link.",
                    Data = new { expiredOrInvalidToken = true, canResend = true }
                });
            }

            var resetResult = await userManager.ResetPasswordAsync(user, request.Token, request.NewPassword);
            if (!resetResult.Succeeded)
            {
                var isInvalidToken = resetResult.Errors.Any(e =>
                    string.Equals(e.Code, "InvalidToken", StringComparison.OrdinalIgnoreCase));

                _logger.LogInformation(
                    "ResetPasswordWithToken: Outcome={Outcome} UserId={UserId} RequestId={RequestId}",
                    isInvalidToken ? "token_invalido" : "senha_invalida",
                    LogSanitizer.Sanitize(user.Id),
                    requestId);

                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = isInvalidToken
                        ? "Link de redefinição inválido, expirado ou já utilizado. Solicite um novo link."
                        : string.Join("; ", resetResult.Errors.Select(e => e.Description)),
                    Data = new { expiredOrInvalidToken = isInvalidToken, canResend = true }
                });
            }

            // Req 9.10: invalida imediatamente o token após redefinição bem-sucedida
            await userManager.UpdateSecurityStampAsync(user);

            _logger.LogInformation(
                "ResetPasswordWithToken: Outcome=concluido UserId={UserId} RequestId={RequestId}",
                LogSanitizer.Sanitize(user.Id),
                requestId);

            return Ok(new ApiResponse<object>
            {
                Success = true,
                Message = "Senha redefinida com sucesso. Você já pode entrar na sua conta."
            });
        }
    }
}
