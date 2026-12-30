using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace SingularSystem.Domain.Privacy
{
    public interface IDsarStorageCleaner
    {
        Task<int> DeleteObjectsAsync(
            IReadOnlyCollection<string> objectKeys,
            CancellationToken cancellationToken = default);
    }

    public sealed record DsarErasureRequest(string Reason);

    public sealed record DsarErasureResult(
        Guid StudentId,
        int SignatureEnvelopesCancelled,
        int ValidationCodesRemoved,
        int StorageObjectsDeleted,
        int AttachmentsRemoved,
        int ConsentsAnonymized,
        DateTime CompletedAtUtc);

    public sealed record DsarStudentExportPackage(
        DateTime GeneratedAtUtc,
        string LegalReference,
        object Student,
        IReadOnlyList<object> Disabilities,
        IReadOnlyList<object> Disorders,
        IReadOnlyList<object> Consents,
        IReadOnlyList<object> BaseDocuments,
        IReadOnlyList<object> Peis,
        IReadOnlyList<object> Paees,
        IReadOnlyList<object> Reports,
        IReadOnlyList<object> PortageGuides,
        IReadOnlyList<object> RegularTeacherEvaluationDocuments,
        IReadOnlyList<object> Attachments,
        IReadOnlyList<object> DocumentValidations);

    public sealed record DsarUserExportPackage(
        DateTime GeneratedAtUtc,
        string LegalReference,
        object Account,
        IReadOnlyList<object> Roles,
        IReadOnlyList<object> TermAcceptances,
        IReadOnlyList<object> Subscriptions);

    public interface IDsarService
    {
        Task<PrivacyOperationResult<DsarStudentExportPackage>> ExportStudentDataPackageAsync(
            ClaimsPrincipal caller,
            Guid studentId,
            string? sourceIp = null,
            string? userAgent = null,
            string? correlationId = null,
            CancellationToken cancellationToken = default);

        byte[] BuildZipPackage(DsarStudentExportPackage package);

        Task<PrivacyOperationResult<DsarErasureResult>> AnonymizeAndEraseStudentAsync(
            ClaimsPrincipal caller,
            Guid studentId,
            DsarErasureRequest request,
            string? sourceIp = null,
            string? userAgent = null,
            string? correlationId = null,
            CancellationToken cancellationToken = default);

        Task<PrivacyOperationResult<DsarUserExportPackage>> ExportCurrentUserDataAsync(
            ClaimsPrincipal caller,
            string? sourceIp = null,
            string? userAgent = null,
            string? correlationId = null,
            CancellationToken cancellationToken = default);
    }
}
