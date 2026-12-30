using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Security;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    public sealed class MfaService : IMfaService
    {
        public const string ChallengePurpose = "SingularSystem.MfaLoginChallenge.v1";
        public const string IssuerName = "Singular System";
        private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);

        private readonly UserManager<ApplicationUser> _userManager;
        private readonly ITimeLimitedDataProtector _challengeProtector;
        private readonly ISecurityAuditLogger? _auditLogger;

        public MfaService(
            UserManager<ApplicationUser> userManager,
            IDataProtectionProvider dataProtectionProvider,
            ISecurityAuditLogger? auditLogger = null)
        {
            _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
            ArgumentNullException.ThrowIfNull(dataProtectionProvider);
            _challengeProtector = dataProtectionProvider
                .CreateProtector(ChallengePurpose)
                .ToTimeLimitedDataProtector();
            _auditLogger = auditLogger;
        }

        public async Task<MfaOperationResult<MfaStatusDto>> GetStatusAsync(ApplicationUser user, IList<string> roles)
        {
            var isMandatory = roles.Contains("Admin", StringComparer.OrdinalIgnoreCase);
            var recoveryLeft = await _userManager.CountRecoveryCodesAsync(user);
            return new MfaOperationResult<MfaStatusDto>(
                true,
                200,
                null,
                "Status de autenticação em dois fatores (2FA).",
                new MfaStatusDto(user.TwoFactorEnabled, isMandatory, recoveryLeft));
        }

        public async Task<MfaOperationResult<MfaSetupDto>> BeginSetupAsync(ApplicationUser user)
        {
            var unformattedKey = await _userManager.GetAuthenticatorKeyAsync(user);
            if (string.IsNullOrEmpty(unformattedKey))
            {
                await _userManager.ResetAuthenticatorKeyAsync(user);
                unformattedKey = await _userManager.GetAuthenticatorKeyAsync(user);
            }

            var formatted = FormatKey(unformattedKey!);
            var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName ?? user.Id : user.Email;
            var otpUri = string.Format(
                CultureInfo.InvariantCulture,
                "otpauth://totp/{0}:{1}?secret={2}&issuer={0}&digits=6",
                UrlEncoder.Default.Encode(IssuerName),
                UrlEncoder.Default.Encode(email),
                unformattedKey);

            var qrSvg = QrCodeSvg.Render(otpUri, sizePx: 200);
            var qrCodeDataUri = "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(qrSvg));

            return new MfaOperationResult<MfaSetupDto>(
                true,
                200,
                null,
                "QR Code e chave TOTP gerados. Escaneie com seu aplicativo autenticador e confirme com o código de 6 dígitos.",
                new MfaSetupDto(unformattedKey!, formatted, otpUri, qrCodeDataUri));
        }

        public async Task<MfaOperationResult<MfaRecoveryCodesDto>> EnableAsync(
            ApplicationUser user,
            IList<string> roles,
            string code,
            CancellationToken cancellationToken = default)
        {
            var normalizedCode = NormalizeCode(code);
            if (normalizedCode.Length != 6)
            {
                return new MfaOperationResult<MfaRecoveryCodesDto>(
                    false, 400, "INVALID_MFA_CODE", "Informe o código TOTP de 6 dígitos.");
            }

            var isValid = await _userManager.VerifyTwoFactorTokenAsync(
                user,
                _userManager.Options.Tokens.AuthenticatorTokenProvider,
                normalizedCode);

            if (!isValid)
            {
                return new MfaOperationResult<MfaRecoveryCodesDto>(
                    false, 400, "INVALID_MFA_CODE", "Código TOTP inválido ou expirado.");
            }

            await _userManager.SetTwoFactorEnabledAsync(user, true);
            var recoveryCodes = (await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))?.ToList()
                                ?? new List<string>();

            if (_auditLogger is not null)
            {
                await _auditLogger.LogAsync(new SecurityAuditEntry(
                    EventType: "MfaEnabled",
                    Outcome: "Success",
                    ActorUserId: user.Id,
                    ActorRole: string.Join(",", roles),
                    TenantId: user.TenantId,
                    TargetEntityType: nameof(ApplicationUser),
                    TargetEntityId: user.Id,
                    StatusCode: 200), cancellationToken);
            }

            return new MfaOperationResult<MfaRecoveryCodesDto>(
                true,
                200,
                null,
                "Autenticação em dois fatores (2FA) ativada. Guarde os códigos de recuperação em local seguro.",
                new MfaRecoveryCodesDto(recoveryCodes));
        }

        public async Task<MfaOperationResult<bool>> DisableAsync(
            ApplicationUser user,
            IList<string> roles,
            string currentPassword,
            CancellationToken cancellationToken = default)
        {
            if (roles.Contains("Admin", StringComparer.OrdinalIgnoreCase))
            {
                return new MfaOperationResult<bool>(
                    false,
                    403,
                    "MFA_REQUIRED_FOR_ADMIN",
                    "Contas Admin são obrigadas a manter a autenticação em dois fatores (2FA) ativa.");
            }

            if (string.IsNullOrWhiteSpace(currentPassword) || !await _userManager.CheckPasswordAsync(user, currentPassword))
            {
                return new MfaOperationResult<bool>(
                    false, 400, "INVALID_PASSWORD", "Senha atual inválida.");
            }

            await _userManager.SetTwoFactorEnabledAsync(user, false);
            await _userManager.ResetAuthenticatorKeyAsync(user);

            if (_auditLogger is not null)
            {
                await _auditLogger.LogAsync(new SecurityAuditEntry(
                    EventType: "MfaDisabled",
                    Outcome: "Success",
                    ActorUserId: user.Id,
                    ActorRole: string.Join(",", roles),
                    TenantId: user.TenantId,
                    TargetEntityType: nameof(ApplicationUser),
                    TargetEntityId: user.Id,
                    StatusCode: 200), cancellationToken);
            }

            return new MfaOperationResult<bool>(true, 200, null, "Autenticação em dois fatores (2FA) desativada.", true);
        }

        public async Task<MfaOperationResult<MfaRecoveryCodesDto>> RegenerateRecoveryCodesAsync(
            ApplicationUser user,
            IList<string> roles,
            CancellationToken cancellationToken = default)
        {
            if (!user.TwoFactorEnabled)
            {
                return new MfaOperationResult<MfaRecoveryCodesDto>(
                    false, 400, "MFA_NOT_ENABLED", "Ative o 2FA antes de gerar novos códigos de recuperação.");
            }

            var codes = (await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))?.ToList()
                        ?? new List<string>();

            if (_auditLogger is not null)
            {
                await _auditLogger.LogAsync(new SecurityAuditEntry(
                    EventType: "MfaRecoveryCodesRegenerated",
                    Outcome: "Success",
                    ActorUserId: user.Id,
                    ActorRole: string.Join(",", roles),
                    TenantId: user.TenantId,
                    TargetEntityType: nameof(ApplicationUser),
                    TargetEntityId: user.Id,
                    StatusCode: 200), cancellationToken);
            }

            return new MfaOperationResult<MfaRecoveryCodesDto>(
                true,
                200,
                null,
                "Novos códigos de recuperação gerados. Os códigos anteriores foram invalidados.",
                new MfaRecoveryCodesDto(codes));
        }

        public string CreateLoginChallengeToken(ApplicationUser user)
        {
            var payload = $"{user.Id}|{user.SecurityStamp ?? string.Empty}";
            return _challengeProtector.Protect(payload, ChallengeLifetime);
        }

        public bool TryValidateLoginChallengeToken(string challengeToken, out string userId)
        {
            userId = string.Empty;
            if (string.IsNullOrWhiteSpace(challengeToken)) return false;
            try
            {
                var unprotected = _challengeProtector.Unprotect(challengeToken);
                var parts = unprotected.Split('|', 2);
                if (parts.Length < 1 || string.IsNullOrWhiteSpace(parts[0]))
                    return false;

                userId = parts[0];
                return true;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> VerifyLoginCodeAsync(ApplicationUser user, string? totpCode, string? recoveryCode)
        {
            if (!string.IsNullOrWhiteSpace(totpCode))
            {
                var normalized = NormalizeCode(totpCode);
                if (normalized.Length == 6)
                {
                    var ok = await _userManager.VerifyTwoFactorTokenAsync(
                        user,
                        _userManager.Options.Tokens.AuthenticatorTokenProvider,
                        normalized);
                    if (ok) return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(recoveryCode))
            {
                var trimmedRecovery = recoveryCode.Trim();
                var redeem = await _userManager.RedeemTwoFactorRecoveryCodeAsync(user, trimmedRecovery);
                if (redeem.Succeeded) return true;
            }

            return false;
        }

        private static string NormalizeCode(string? raw) =>
            string.IsNullOrWhiteSpace(raw)
                ? string.Empty
                : raw.Replace(" ", string.Empty).Replace("-", string.Empty).Trim();

        private static string FormatKey(string unformattedKey)
        {
            var result = new StringBuilder();
            var pos = 0;
            while (pos + 4 < unformattedKey.Length)
            {
                result.Append(unformattedKey.AsSpan(pos, 4)).Append(' ');
                pos += 4;
            }
            if (pos < unformattedKey.Length)
            {
                result.Append(unformattedKey.AsSpan(pos));
            }
            return result.ToString().ToLowerInvariant();
        }
    }
}
