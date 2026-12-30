using System;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;

namespace SingularSystem.Jobs
{
    public enum PublicAccountEmailType
    {
        FirstAccessResend = 1,
        PasswordReset = 2
    }

    public interface IPublicAccountEmailJob
    {
        Task ExecuteAsync(
            string normalizedEmail,
            PublicAccountEmailType emailType,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Job Hangfire executado fora da requisição HTTP para os endpoints públicos de reenvio
    /// de primeiro acesso e pedido de redefinição de senha (Req 4.2–4.4, 9.3–9.6, 17.3).
    /// Garante resposta HTTP indistinguível e evita captura de DbContext/UserManager descartados.
    /// </summary>
    [Queue(CheckoutJobIds.CheckoutEmailQueue)]
    public sealed class PublicAccountEmailJob : IPublicAccountEmailJob
    {
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IProvisioningService _provisioningService;
        private readonly ICheckoutJobScheduler _jobScheduler;
        private readonly ILogger<PublicAccountEmailJob> _logger;
        private readonly CheckoutOptions _checkoutOptions;
        private readonly CheckoutPayloadProtector? _payloadProtector;

        public PublicAccountEmailJob(
            UserManager<ApplicationUser> userManager,
            IProvisioningService provisioningService,
            ICheckoutJobScheduler jobScheduler,
            ILogger<PublicAccountEmailJob> logger,
            IOptions<CheckoutOptions>? checkoutOptions = null,
            CheckoutPayloadProtector? payloadProtector = null)
        {
            _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
            _provisioningService = provisioningService ?? throw new ArgumentNullException(nameof(provisioningService));
            _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _checkoutOptions = checkoutOptions?.Value ?? new CheckoutOptions();
            _payloadProtector = payloadProtector;
        }

        public async Task ExecuteAsync(
            string normalizedEmail,
            PublicAccountEmailType emailType,
            CancellationToken cancellationToken = default)
        {
            var correlationId = Guid.NewGuid().ToString("N")[..12];

            if (string.IsNullOrWhiteSpace(normalizedEmail))
            {
                _logger.LogInformation(
                    "PublicAccountEmailJob: Type={EmailType} Outcome=ignored CorrelationId={CorrelationId}",
                    emailType, correlationId);
                return;
            }

            var user = await _userManager.FindByEmailAsync(normalizedEmail.Trim());
            if (user is null || !user.IsActive || string.IsNullOrWhiteSpace(user.Email))
            {
                _logger.LogInformation(
                    "PublicAccountEmailJob: Type={EmailType} Outcome=ignored CorrelationId={CorrelationId}",
                    emailType, correlationId);
                return;
            }

            var opaqueUserId = LogSanitizer.Sanitize(user.Id);

            if (emailType == PublicAccountEmailType.FirstAccessResend)
            {
                if (!user.MustChangePassword)
                {
                    _logger.LogInformation(
                        "PublicAccountEmailJob: Type={EmailType} Outcome=ignored UserId={UserId} CorrelationId={CorrelationId}",
                        emailType, opaqueUserId, correlationId);
                    return;
                }

                await _provisioningService.ResendFirstAccessAsync(user.Id, cancellationToken);

                _logger.LogInformation(
                    "PublicAccountEmailJob: Type={EmailType} Outcome=sent UserId={UserId} CorrelationId={CorrelationId}",
                    emailType, opaqueUserId, correlationId);
                return;
            }

            if (emailType == PublicAccountEmailType.PasswordReset)
            {
                // Req 9.5: conta ativa aguardando primeiro acesso delega ao reenvio de primeiro acesso
                if (user.MustChangePassword)
                {
                    await _provisioningService.ResendFirstAccessAsync(user.Id, cancellationToken);

                    _logger.LogInformation(
                        "PublicAccountEmailJob: Type={EmailType} Outcome=delegated_first_access UserId={UserId} CorrelationId={CorrelationId}",
                        emailType, opaqueUserId, correlationId);
                    return;
                }

                // Req 9.4 & 17.3: gera token e enfileira PasswordReset com Nonce_Email único e ExternalOrderId opaco
                var resetToken = await _userManager.GeneratePasswordResetTokenAsync(user);
                var queuedResetToken = _payloadProtector is not null
                    ? _payloadProtector.ProtectToken(resetToken)
                    : resetToken;
                var nonce = Guid.NewGuid().ToString("N");

                _jobScheduler.EnqueueEmail(new CheckoutEmailDispatchRequest(
                    Gateway: _checkoutOptions.GetEffectiveDefaultGateway(),
                    ExternalOrderId: $"pwreset-{user.Id}",
                    EmailType: CheckoutEmailType.PasswordReset,
                    RecipientEmail: user.Email,
                    RecipientName: user.FullName,
                    FirstAccessToken: queuedResetToken,
                    ResendNonce: nonce));

                _logger.LogInformation(
                    "PublicAccountEmailJob: Type={EmailType} Outcome=sent UserId={UserId} CorrelationId={CorrelationId}",
                    emailType, opaqueUserId, correlationId);
            }
        }
    }
}
