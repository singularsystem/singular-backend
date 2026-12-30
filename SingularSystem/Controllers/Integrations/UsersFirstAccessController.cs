using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;

namespace SingularSystem.Controllers
{
    public sealed class ResendFirstAccessRequest
    {
        public string? Email { get; set; }
        public string? UserId { get; set; }
    }

    public sealed class FirstAccessResendPublicRequest
    {
        public string? Email { get; set; }
    }

    public sealed class CompleteFirstAccessRequest
    {
        public string Email { get; set; } = string.Empty;
        public string Token { get; set; } = string.Empty;
        public string NewPassword { get; set; } = string.Empty;
    }

    /// <summary>
    /// Endpoints de primeiro acesso e reenvio de token de definição de senha do Módulo 4
    /// (Req 5.4, 5.5, 5.7, 5.8 do backend; Req 2.5, 4.1–4.10 do frontend).
    /// </summary>
    [Route("api/v1/users")]
    [ApiController]
    public sealed class UsersFirstAccessController : ControllerBase
    {
        public const string PublicResendFixedMessage =
            "Se existir uma conta aguardando primeiro acesso para este e-mail, enviaremos um novo link.";

        private readonly IProvisioningService? _provisioningService;
        private readonly UserManager<ApplicationUser>? _userManager;
        private readonly IEmailRateLimiter? _emailRateLimiter;
        private readonly IBackgroundJobClient? _backgroundJobs;
        private readonly ILogger<UsersFirstAccessController> _logger;

        [ActivatorUtilitiesConstructor]
        public UsersFirstAccessController(
            IProvisioningService provisioningService,
            UserManager<ApplicationUser> userManager,
            IEmailRateLimiter emailRateLimiter,
            IBackgroundJobClient backgroundJobs,
            ILogger<UsersFirstAccessController> logger)
        {
            _provisioningService = provisioningService ?? throw new ArgumentNullException(nameof(provisioningService));
            _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
            _emailRateLimiter = emailRateLimiter ?? throw new ArgumentNullException(nameof(emailRateLimiter));
            _backgroundJobs = backgroundJobs ?? throw new ArgumentNullException(nameof(backgroundJobs));
            _logger = logger ?? NullLogger<UsersFirstAccessController>.Instance;
        }

        /// <summary>
        /// Construtor auxiliar para testes unitários do endpoint autenticado/complete-first-access.
        /// </summary>
        public UsersFirstAccessController(
            IProvisioningService provisioningService,
            UserManager<ApplicationUser> userManager)
        {
            _provisioningService = provisioningService ?? throw new ArgumentNullException(nameof(provisioningService));
            _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
            _logger = NullLogger<UsersFirstAccessController>.Instance;
        }

        /// <summary>
        /// Construtor isolado sem UserManager/DbContext para testes que provam que o endpoint público
        /// nunca consulta o banco na thread da requisição.
        /// </summary>
        public UsersFirstAccessController(
            IEmailRateLimiter emailRateLimiter,
            IBackgroundJobClient backgroundJobs,
            ILogger<UsersFirstAccessController>? logger = null)
        {
            _emailRateLimiter = emailRateLimiter ?? throw new ArgumentNullException(nameof(emailRateLimiter));
            _backgroundJobs = backgroundJobs ?? throw new ArgumentNullException(nameof(backgroundJobs));
            _logger = logger ?? NullLogger<UsersFirstAccessController>.Instance;
        }

        /// <summary>
        /// Reenvio público do link de primeiro acesso (Req 4.1–4.10).
        /// Nunca consulta UserManager nem DbContext na requisição: valida, aplica rate-limit por e-mail,
        /// enfileira exatamente 1 execução de <see cref="IPublicAccountEmailJob"/> e devolve 200 fixo.
        /// </summary>
        [HttpPost("first-access/resend")]
        [AllowAnonymous]
        [EnableRateLimiting("public-account-email")]
        public IActionResult FirstAccessResendPublic([FromBody] FirstAccessResendPublicRequest? request)
        {
            var requestId = LogSanitizer.Sanitize(HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N"));

            if (!PublicAccountEmailValidator.TryValidateAndNormalize(request?.Email, out var normalizedEmail))
            {
                _logger.LogInformation(
                    "FirstAccessResendPublic: Outcome=invalido RequestId={RequestId}",
                    requestId);

                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Informe um endereço de e-mail válido com no máximo 254 caracteres."
                });
            }

            if (_emailRateLimiter is null || _backgroundJobs is null)
            {
                throw new InvalidOperationException("Dependências do reenvio público não configuradas.");
            }

            if (!_emailRateLimiter.TryAcquire(normalizedEmail, out var retryAfter))
            {
                var seconds = Math.Clamp((int)Math.Ceiling(retryAfter.TotalSeconds), 1, 3600);
                if (Response is not null)
                {
                    Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                }

                _logger.LogWarning(
                    "FirstAccessResendPublic: Outcome=limitado RequestId={RequestId}",
                    requestId);

                return StatusCode(StatusCodes.Status429TooManyRequests, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Muitas solicitações para este e-mail. Aguarde antes de tentar novamente."
                });
            }

            _backgroundJobs.Enqueue<IPublicAccountEmailJob>(job =>
                job.ExecuteAsync(normalizedEmail, PublicAccountEmailType.FirstAccessResend, CancellationToken.None));

            _logger.LogInformation(
                "FirstAccessResendPublic: Outcome=enfileirado RequestId={RequestId}",
                requestId);

            return Ok(new ApiResponse<object>
            {
                Success = true,
                Message = PublicResendFixedMessage
            });
        }

        /// <summary>
        /// Reenvia o e-mail de primeiro acesso com novo token de uso único (validade configurável, default 24h)
        /// reutilizando os dados de provisionamento já commitados, sem reexecutar o Fluxo 1 (Req 5.5, 5.8).
        /// Restrito à própria conta autenticada ou a um administrador (Req 4.8).
        /// </summary>
        [HttpPost("resend-first-access")]
        [Authorize]
        public async Task<IActionResult> ResendFirstAccess(
            [FromBody] ResendFirstAccessRequest? request,
            CancellationToken cancellationToken)
        {
            if (_provisioningService is null)
            {
                throw new InvalidOperationException("IProvisioningService não configurado.");
            }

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

            if (!isAdmin && _emailRateLimiter is not null)
            {
                var limitKey = callerEmail ?? callerId;
                if (!_emailRateLimiter.TryAcquire(limitKey.Trim().ToLowerInvariant(), out var retryAfter))
                {
                    var seconds = Math.Clamp((int)Math.Ceiling(retryAfter.TotalSeconds), 1, 3600);
                    if (Response is not null)
                    {
                        Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                    }
                    return StatusCode(StatusCodes.Status429TooManyRequests, new ApiResponse<object>
                    {
                        Success = false,
                        Message = "Muitas solicitações para este e-mail. Aguarde antes de tentar novamente."
                    });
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
        /// (Req 5.4, 5.5, 5.7, R2.5). Invalida imediatamente o token após sucesso via atualização do SecurityStamp.
        /// </summary>
        [HttpPost("complete-first-access")]
        [AllowAnonymous]
        [EnableRateLimiting("auth-token-submit")]
        public async Task<IActionResult> CompleteFirstAccess([FromBody] CompleteFirstAccessRequest request)
        {
            if (_userManager is null)
            {
                throw new InvalidOperationException("UserManager não configurado.");
            }

            var requestId = LogSanitizer.Sanitize(HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N"));

            if (request is null ||
                string.IsNullOrWhiteSpace(request.Email) ||
                string.IsNullOrWhiteSpace(request.Token) ||
                string.IsNullOrWhiteSpace(request.NewPassword))
            {
                _logger.LogInformation(
                    "CompleteFirstAccess: Outcome=invalido RequestId={RequestId}",
                    requestId);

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
                _logger.LogInformation(
                    "CompleteFirstAccess: Outcome=token_invalido RequestId={RequestId}",
                    requestId);

                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Token de primeiro acesso inválido, expirado ou já utilizado. Solicite um novo link.",
                    Data = new { canResend = true, expiredOrInvalidToken = true }
                });
            }

            var resetResult = await _userManager.ResetPasswordAsync(user, request.Token, request.NewPassword);
            if (!resetResult.Succeeded)
            {
                var isInvalidToken = resetResult.Errors.Any(e =>
                    string.Equals(e.Code, "InvalidToken", StringComparison.OrdinalIgnoreCase));

                _logger.LogInformation(
                    "CompleteFirstAccess: Outcome={Outcome} UserId={UserId} RequestId={RequestId}",
                    isInvalidToken ? "token_invalido" : "senha_invalida",
                    LogSanitizer.Sanitize(user.Id),
                    requestId);

                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = isInvalidToken
                        ? "Token de primeiro acesso inválido, expirado ou já utilizado. Solicite um novo link."
                        : string.Join("; ", resetResult.Errors.Select(e => e.Description)),
                    Data = new { canResend = true, expiredOrInvalidToken = isInvalidToken }
                });
            }

            user.MustChangePassword = false;
            user.UpdatedAt = DateTime.UtcNow;
            await _userManager.UpdateAsync(user);

            // Invalida definitivamente qualquer reutilização do token anterior
            await _userManager.UpdateSecurityStampAsync(user);

            _logger.LogInformation(
                "CompleteFirstAccess: Outcome=concluido UserId={UserId} RequestId={RequestId}",
                LogSanitizer.Sanitize(user.Id),
                requestId);

            return Ok(new ApiResponse<object>
            {
                Success = true,
                Message = "Senha definida com sucesso. Você já pode autenticar-se e acessar seu plano ativo.",
                Data = new { userId = user.Id, authenticatedRequired = true }
            });
        }
    }
}
