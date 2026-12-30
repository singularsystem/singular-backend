using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SingularSystem.Models.Entities;

namespace SingularSystem.Domain.Security
{
    public sealed record MfaStatusDto(
        bool TwoFactorEnabled,
        bool IsMandatoryForUser);

    public sealed record MfaSetupDto(
        string SharedKey,
        string FormattedSharedKey,
        string OtpAuthUri,
        string? QrCodeDataUri = null);

    public sealed record MfaEnableRequest(string Code);

    public sealed record MfaDisableRequest(string CurrentPassword, string? Code = null);

    public sealed record MfaVerifyLoginRequest(string ChallengeToken, string? Code = null);

    public sealed record MfaEnableResultDto(
        bool TwoFactorEnabled,
        System.DateTime? TokenExpiration = null);

    public sealed record MfaOperationResult<T>(
        bool Success,
        int StatusCode,
        string? ErrorCode,
        string Message,
        T? Data = default);

    public interface IMfaService
    {
        Task<MfaOperationResult<MfaStatusDto>> GetStatusAsync(ApplicationUser user, IList<string> roles);
        Task<MfaOperationResult<MfaSetupDto>> BeginSetupAsync(ApplicationUser user);
        Task<MfaOperationResult<MfaEnableResultDto>> EnableAsync(
            ApplicationUser user,
            IList<string> roles,
            string code,
            CancellationToken cancellationToken = default);
        Task<MfaOperationResult<bool>> DisableAsync(
            ApplicationUser user,
            IList<string> roles,
            string currentPassword,
            CancellationToken cancellationToken = default);
        string CreateLoginChallengeToken(ApplicationUser user);
        bool TryValidateLoginChallengeToken(string challengeToken, out string userId);
        Task<bool> VerifyLoginCodeAsync(ApplicationUser user, string? totpCode);
    }
}
