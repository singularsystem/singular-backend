using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace SingularSystem.Domain.Privacy
{
    public static class GuardianLegalBases
    {
        public const string GuardianConsentArt14 = "GuardianConsent_Art14";
        public const string PublicPolicyArt7III = "PublicPolicy_Art7III";
        public const string HealthProtectionArt11IIf = "HealthProtection_Art11IIf";
        public const string LegalObligationArt7II = "LegalObligation_Art7II";

        public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            GuardianConsentArt14,
            PublicPolicyArt7III,
            HealthProtectionArt11IIf,
            LegalObligationArt7II
        };
    }

    public sealed record RecordGuardianConsentRequest(
        string LegalBasis,
        string GuardianName,
        string GuardianRelationship,
        string GuardianDocument,
        string? ConsentTermVersion = null,
        Guid? EvidenceAttachmentId = null);

    public sealed record RevokeGuardianConsentRequest(string Reason);

    public sealed record GuardianConsentDto(
        Guid Id,
        Guid StudentId,
        string LegalBasis,
        string GuardianName,
        string GuardianRelationship,
        string GuardianDocumentHashPrefix,
        string ConsentTermVersion,
        DateTime GrantedAtUtc,
        DateTime? RevokedAtUtc,
        string? RevocationReason,
        Guid? EvidenceAttachmentId,
        string RecordedByUserId);

    public sealed record PrivacyOperationResult<T>(
        bool Success,
        int StatusCode,
        string? ErrorCode,
        string Message,
        T? Data = default);

    public interface IGuardianConsentService
    {
        Task<PrivacyOperationResult<GuardianConsentDto>> RecordConsentAsync(
            ClaimsPrincipal caller,
            Guid studentId,
            RecordGuardianConsentRequest request,
            string? sourceIp,
            string? userAgent,
            string? correlationId,
            CancellationToken cancellationToken = default);

        Task<PrivacyOperationResult<IReadOnlyList<GuardianConsentDto>>> ListByStudentAsync(
            ClaimsPrincipal caller,
            Guid studentId,
            CancellationToken cancellationToken = default);

        Task<PrivacyOperationResult<GuardianConsentDto>> RevokeConsentAsync(
            ClaimsPrincipal caller,
            Guid consentId,
            RevokeGuardianConsentRequest request,
            string? sourceIp,
            string? userAgent,
            string? correlationId,
            CancellationToken cancellationToken = default);
    }
}
