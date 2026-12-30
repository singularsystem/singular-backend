using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SingularSystem.Domain.Access;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Privacy;
using SingularSystem.Interfaces;
using SingularSystem.Models.Entities;
using SingularSystem.Security;

namespace SingularSystem.Services
{
    public sealed class DsarService : IDsarService
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        private readonly AppDbContext _db;
        private readonly IClinicalAccessGuard _accessGuard;
        private readonly IDsarStorageCleaner _storageCleaner;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly ISignatureService? _signatureService;
        private readonly ISecurityAuditLogger? _auditLogger;
        private readonly ILogger<DsarService>? _logger;

        public DsarService(
            AppDbContext db,
            IClinicalAccessGuard accessGuard,
            IDsarStorageCleaner storageCleaner,
            UserManager<ApplicationUser> userManager,
            ISignatureService? signatureService = null,
            ISecurityAuditLogger? auditLogger = null,
            ILogger<DsarService>? logger = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _accessGuard = accessGuard ?? throw new ArgumentNullException(nameof(accessGuard));
            _storageCleaner = storageCleaner ?? throw new ArgumentNullException(nameof(storageCleaner));
            _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
            _signatureService = signatureService;
            _auditLogger = auditLogger;
            _logger = logger;
        }

        public async Task<PrivacyOperationResult<DsarStudentExportPackage>> ExportStudentDataPackageAsync(
            ClaimsPrincipal caller,
            Guid studentId,
            string? sourceIp = null,
            string? userAgent = null,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
        {
            var access = await _accessGuard.AuthorizeStudentAsync(caller, studentId, ignoreQueryFilters: true, ct: cancellationToken);
            if (!access.IsAllowed || access.Student is null || access.User is null)
            {
                return Fail<DsarStudentExportPackage>(
                    access.StatusCode,
                    access.StatusCode == 404 ? "STUDENT_NOT_FOUND" : "FORBIDDEN",
                    access.ErrorMessage ?? "Acesso negado.");
            }

            var student = access.Student;

            var disabilities = await _db.Student_TypeOfDisabilities.AsNoTracking()
                .Where(d => d.StudentID == studentId)
                .Select(d => (object)new { d.ID, Disability = d.Disability.ToString() })
                .ToListAsync(cancellationToken);

            var disorders = await _db.Student_TypeOfDisorders.AsNoTracking()
                .Where(d => d.StudentID == studentId)
                .Select(d => (object)new { d.ID, Disorder = d.Disorder.ToString() })
                .ToListAsync(cancellationToken);

            var consents = await _db.GuardianConsentRecords.AsNoTracking()
                .Where(c => c.StudentId == studentId)
                .OrderByDescending(c => c.GrantedAtUtc)
                .Select(c => (object)new
                {
                    c.Id,
                    c.LegalBasis,
                    c.GuardianName,
                    c.GuardianRelationship,
                    GuardianDocumentHashPrefix = c.GuardianDocumentHash.Length >= 8 ? c.GuardianDocumentHash.Substring(0, 8) + "…" : "…",
                    c.ConsentTermVersion,
                    c.GrantedAtUtc,
                    c.RevokedAtUtc,
                    c.RevocationReason,
                    c.EvidenceAttachmentId
                })
                .ToListAsync(cancellationToken);

            var baseDocs = await _db.BaseDocuments.AsNoTracking()
                .Where(d => d.StudentID == studentId)
                .Select(d => (object)new { d.ID, d.CreatedAt, d.UpdatedAt, d.UnifiedAt })
                .ToListAsync(cancellationToken);

            var peis = await _db.PEIs.AsNoTracking()
                .Where(d => d.StudentID == studentId)
                .Select(d => (object)new { d.ID, Status = d.DocumentStatus.ToString(), d.CreatedAt, d.UpdatedAt, HasSignatureEnvelope = !string.IsNullOrEmpty(d.DocumentToken) })
                .ToListAsync(cancellationToken);

            var paees = await _db.PAEEs.AsNoTracking()
                .Where(d => d.StudentID == studentId)
                .Select(d => (object)new { d.ID, d.PortageID, Status = d.DocumentStatus.ToString(), d.CreatedAt, d.UpdatedAt, HasSignatureEnvelope = !string.IsNullOrEmpty(d.DocumentToken) })
                .ToListAsync(cancellationToken);

            var reports = await _db.Reports.AsNoTracking()
                .Where(d => d.StudentID == studentId)
                .Select(d => (object)new { d.ID, d.TypeDisability, Status = d.ReportStatus.ToString(), DocumentStatus = d.DocumentStatus.ToString(), d.CreatedAt, d.UpdatedAt, HasSignatureEnvelope = !string.IsNullOrEmpty(d.DocumentToken) })
                .ToListAsync(cancellationToken);

            var portageGuides = await _db.PortageGuides.AsNoTracking()
                .Where(d => d.StudentID == studentId)
                .Select(d => (object)new { d.ID, d.CreatedAt, d.UpdatedAt })
                .ToListAsync(cancellationToken);

            var caseStudies = await _db.RegularTeacherEvaluationDocuments.AsNoTracking()
                .Where(d => d.StudentID == studentId)
                .Select(d => (object)new { d.ID, Status = d.EvaluationStatus.ToString(), DocumentStatus = d.DocumentStatus.ToString(), d.CreatedAt, d.UpdatedAt, HasSignatureEnvelope = !string.IsNullOrEmpty(d.DocumentToken) })
                .ToListAsync(cancellationToken);

            var attachments = await _db.Attachments.AsNoTracking()
                .Where(a => a.StudentID == studentId)
                .Select(a => (object)new { a.ID, a.FileName, a.S3Bucket, a.CreatedAt })
                .ToListAsync(cancellationToken);

            var allDocIds = await _db.BaseDocuments.AsNoTracking()
                .Where(d => d.StudentID == studentId)
                .Select(d => d.ID)
                .ToListAsync(cancellationToken);

            var validations = allDocIds.Count == 0
                ? new List<object>()
                : await _db.DocumentValidations.AsNoTracking()
                    .Where(v => allDocIds.Contains(v.DocumentId))
                    .Select(v => (object)new { v.Id, v.DocumentId, v.DocumentType })
                    .ToListAsync(cancellationToken);

            var package = new DsarStudentExportPackage(
                GeneratedAtUtc: DateTime.UtcNow,
                LegalReference: "LGPD Art. 18, II e V (Acesso e Portabilidade)",
                Student: new
                {
                    student.ID,
                    student.FullName,
                    Sex = student.Sex.ToString(),
                    student.DateOfBirth,
                    student.Address,
                    student.State,
                    student.City,
                    Serie = student.Serie.ToString(),
                    student.NameOfPersonResponsible,
                    MaritalStatusParents = student.MaritalStatusParents.ToString(),
                    SkinColor = student.SkinColor.ToString(),
                    student.SUSCard,
                    student.RG,
                    student.CPF,
                    student.SchoolID,
                    student.RegistrationType,
                    student.IsActive,
                    student.CreatedAt,
                    student.UpdatedAt,
                    student.DeactivatedAt
                },
                Disabilities: disabilities,
                Disorders: disorders,
                Consents: consents,
                BaseDocuments: baseDocs,
                Peis: peis,
                Paees: paees,
                Reports: reports,
                PortageGuides: portageGuides,
                RegularTeacherEvaluationDocuments: caseStudies,
                Attachments: attachments,
                DocumentValidations: validations);

            await LogAuditAsync(
                eventType: "DsarExport",
                outcome: "Success",
                actorUserId: access.User.Id,
                actorRole: string.Join(",", access.Roles),
                tenantId: student.TenantId,
                targetEntityType: nameof(Student),
                targetEntityId: studentId.ToString(),
                statusCode: 200,
                sourceIp: sourceIp,
                userAgent: userAgent,
                correlationId: correlationId,
                detailsJson: JsonSerializer.Serialize(new { documentsCount = allDocIds.Count, attachmentsCount = attachments.Count }));

            return new PrivacyOperationResult<DsarStudentExportPackage>(
                true,
                200,
                null,
                "Pacote de dados do titular gerado com sucesso (LGPD Art. 18).",
                package);
        }

        public byte[] BuildZipPackage(DsarStudentExportPackage package)
        {
            ArgumentNullException.ThrowIfNull(package);
            using var ms = new MemoryStream();
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var dataEntry = archive.CreateEntry("student-data.json", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(dataEntry.Open(), Encoding.UTF8))
                {
                    writer.Write(JsonSerializer.Serialize(package, JsonOptions));
                }

                var manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(manifestEntry.Open(), Encoding.UTF8))
                {
                    writer.Write(JsonSerializer.Serialize(new
                    {
                        generatedAtUtc = package.GeneratedAtUtc,
                        legalReference = package.LegalReference,
                        files = new[] { "student-data.json" },
                        schemaVersion = "1.0"
                    }, JsonOptions));
                }
            }
            return ms.ToArray();
        }

        public async Task<PrivacyOperationResult<DsarErasureResult>> AnonymizeAndEraseStudentAsync(
            ClaimsPrincipal caller,
            Guid studentId,
            DsarErasureRequest request,
            string? sourceIp = null,
            string? userAgent = null,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
        {
            var reason = request?.Reason?.Trim() ?? string.Empty;
            if (reason.Length < 10 || reason.Length > 500)
                return Fail<DsarErasureResult>(400, "REASON_REQUIRED", "Justificativa obrigatória (10 a 500 caracteres) para eliminação/anonimização LGPD.");

            var access = await _accessGuard.AuthorizeStudentAsync(caller, studentId, ignoreQueryFilters: true, ct: cancellationToken);
            if (!access.IsAllowed || access.Student is null || access.User is null)
            {
                return Fail<DsarErasureResult>(
                    access.StatusCode,
                    access.StatusCode == 404 ? "STUDENT_NOT_FOUND" : "FORBIDDEN",
                    access.ErrorMessage ?? "Acesso negado.");
            }

            var student = await _db.Students.IgnoreQueryFilters()
                .FirstOrDefaultAsync(s => s.ID == studentId, cancellationToken);
            if (student is null)
                return Fail<DsarErasureResult>(404, "STUDENT_NOT_FOUND", "Estudante não encontrado.");

            // 1. Cancelar envelopes externos no NeckSign ANTES de limpar/anonimizar registros locais
            var cancelledEnvelopes = 0;
            if (_signatureService is not null)
            {
                var peis = await _db.PEIs.Where(d => d.StudentID == studentId && d.DocumentToken != null && d.DocumentToken != "").ToListAsync(cancellationToken);
                foreach (var p in peis)
                {
                    if (await TryCancelEnvelopeAsync(p.ID, "pei")) cancelledEnvelopes++;
                    p.DocumentToken = null;
                }

                var paees = await _db.PAEEs.Where(d => d.StudentID == studentId && d.DocumentToken != null && d.DocumentToken != "").ToListAsync(cancellationToken);
                foreach (var p in paees)
                {
                    if (await TryCancelEnvelopeAsync(p.ID, "paee")) cancelledEnvelopes++;
                    p.DocumentToken = null;
                }

                var reports = await _db.Reports.Where(d => d.StudentID == studentId && d.DocumentToken != null && d.DocumentToken != "").ToListAsync(cancellationToken);
                foreach (var r in reports)
                {
                    if (await TryCancelEnvelopeAsync(r.ID, "report")) cancelledEnvelopes++;
                    r.DocumentToken = null;
                }

                var caseStudies = await _db.RegularTeacherEvaluationDocuments.Where(d => d.StudentID == studentId && d.DocumentToken != null && d.DocumentToken != "").ToListAsync(cancellationToken);
                foreach (var cs in caseStudies)
                {
                    if (await TryCancelEnvelopeAsync(cs.ID, "caseStudy")) cancelledEnvelopes++;
                    cs.DocumentToken = null;
                }
            }

            // 2. Remover códigos de validação pública (invalidar QR Codes)
            var docIds = await _db.BaseDocuments
                .Where(d => d.StudentID == studentId)
                .Select(d => d.ID)
                .ToListAsync(cancellationToken);

            var validations = docIds.Count == 0
                ? new List<DocumentValidation>()
                : await _db.DocumentValidations.Where(v => docIds.Contains(v.DocumentId)).ToListAsync(cancellationToken);
            if (validations.Count > 0)
            {
                _db.DocumentValidations.RemoveRange(validations);
            }

            // 3. Remover objetos no S3 e registros de Attachments
            var attachments = await _db.Attachments.Where(a => a.StudentID == studentId).ToListAsync(cancellationToken);
            var s3Keys = attachments.Select(a => a.S3Key).Where(k => !string.IsNullOrWhiteSpace(k)).ToList();
            var deletedS3 = s3Keys.Count == 0
                ? 0
                : await _storageCleaner.DeleteObjectsAsync(s3Keys, cancellationToken);

            if (attachments.Count > 0)
            {
                _db.Attachments.RemoveRange(attachments);
            }

            // 4. Anonimizar Student e consentimentos relacionados
            var now = DateTime.UtcNow;
            student.FullName = "Titular Anonimizado (LGPD)";
            student.CPF = null;
            student.RG = null;
            student.SUSCard = null;
            student.Address = "Anonimizado";
            student.NameOfPersonResponsible = "Anonimizado";
            student.IsActive = false;
            student.DeactivatedAt = now;
            student.UpdatedAt = now;

            var consents = await _db.GuardianConsentRecords.Where(c => c.StudentId == studentId).ToListAsync(cancellationToken);
            foreach (var c in consents)
            {
                c.GuardianName = "Anonimizado";
                c.EvidenceAttachmentId = null;
                if (!c.RevokedAtUtc.HasValue)
                {
                    c.RevokedAtUtc = now;
                    c.RevocationReason = "Eliminação/anonimização LGPD (Art. 18, VI).";
                }
            }

            await _db.SaveChangesAsync(cancellationToken);

            var erasureResult = new DsarErasureResult(
                StudentId: studentId,
                SignatureEnvelopesCancelled: cancelledEnvelopes,
                ValidationCodesRemoved: validations.Count,
                StorageObjectsDeleted: deletedS3,
                AttachmentsRemoved: attachments.Count,
                ConsentsAnonymized: consents.Count,
                CompletedAtUtc: now);

            await LogAuditAsync(
                eventType: "DsarErasure",
                outcome: "Success",
                actorUserId: access.User.Id,
                actorRole: string.Join(",", access.Roles),
                tenantId: student.TenantId,
                targetEntityType: nameof(Student),
                targetEntityId: studentId.ToString(),
                statusCode: 200,
                sourceIp: sourceIp,
                userAgent: userAgent,
                correlationId: correlationId,
                detailsJson: JsonSerializer.Serialize(new
                {
                    cancelledEnvelopes,
                    validationsRemoved = validations.Count,
                    storageObjectsDeleted = deletedS3,
                    attachmentsRemoved = attachments.Count,
                    consentsAnonymized = consents.Count,
                    reasonLength = reason.Length
                }));

            return new PrivacyOperationResult<DsarErasureResult>(
                true,
                200,
                null,
                "Titular anonimizado e dados/anexos/QR Codes removidos em cascata (LGPD Art. 18, VI).",
                erasureResult);
        }

        public async Task<PrivacyOperationResult<DsarUserExportPackage>> ExportCurrentUserDataAsync(
            ClaimsPrincipal caller,
            string? sourceIp = null,
            string? userAgent = null,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
        {
            var userId = caller?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId))
                return Fail<DsarUserExportPackage>(401, "UNAUTHORIZED", "Usuário não autenticado.");

            var user = await _userManager.FindByIdAsync(userId);
            if (user is null)
                return Fail<DsarUserExportPackage>(404, "USER_NOT_FOUND", "Usuário não encontrado.");

            var roles = await _userManager.GetRolesAsync(user);

            var acceptances = Guid.TryParse(userId, out var userGuid)
                ? await _db.UserTermAcceptances.AsNoTracking()
                    .Where(a => a.UserId == userGuid)
                    .OrderByDescending(a => a.AcceptedAt)
                    .Select(a => (object)new { a.Id, a.TermId, a.AcceptedAt })
                    .ToListAsync(cancellationToken)
                : new List<object>();

            var tenantKey = string.IsNullOrWhiteSpace(user.TenantId) ? user.Id : user.TenantId;
            var subscriptions = await _db.PlanSubscriptions.AsNoTracking()
                .Where(s => s.TenantId == tenantKey)
                .OrderByDescending(s => s.StartDate)
                .Select(s => (object)new
                {
                    s.ID,
                    PlanType = s.PlanType.ToString(),
                    Status = s.Status.ToString(),
                    s.StartDate,
                    s.EndDate,
                    s.QuotaDocuments,
                    s.MaxUsers
                })
                .ToListAsync(cancellationToken);

            var package = new DsarUserExportPackage(
                GeneratedAtUtc: DateTime.UtcNow,
                LegalReference: "LGPD Art. 18, II e V (Acesso e Portabilidade do Titular da Conta)",
                Account: new
                {
                    user.Id,
                    user.UserName,
                    user.FullName,
                    user.Email,
                    user.PhoneNumber,
                    user.State,
                    user.City,
                    user.Address,
                    Sex = user.Sex.ToString(),
                    user.DateOfBirth,
                    user.TwoFactorEnabled,
                    user.CreatedAt,
                    user.LastLogin
                },
                Roles: roles.Cast<object>().ToList(),
                TermAcceptances: acceptances,
                Subscriptions: subscriptions);

            await LogAuditAsync(
                eventType: "DsarSelfExport",
                outcome: "Success",
                actorUserId: user.Id,
                actorRole: string.Join(",", roles),
                tenantId: user.TenantId,
                targetEntityType: nameof(ApplicationUser),
                targetEntityId: user.Id,
                statusCode: 200,
                sourceIp: sourceIp,
                userAgent: userAgent,
                correlationId: correlationId,
                detailsJson: "{\"scope\":\"self\"}");

            return new PrivacyOperationResult<DsarUserExportPackage>(
                true,
                200,
                null,
                "Dados pessoais da conta exportados com sucesso (LGPD Art. 18).",
                package);
        }

        private async Task<bool> TryCancelEnvelopeAsync(Guid docId, string docType)
        {
            try
            {
                return await _signatureService!.DeleteDoc(docId, docType);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(
                    "DsarService: falha ao cancelar envelope {Type} {DocId}: {Error}",
                    docType,
                    docId,
                    LogSanitizer.SanitizeException(ex));
                return false;
            }
        }

        private async Task LogAuditAsync(
            string eventType,
            string outcome,
            string actorUserId,
            string actorRole,
            string? tenantId,
            string targetEntityType,
            string targetEntityId,
            int statusCode,
            string? sourceIp,
            string? userAgent,
            string? correlationId,
            string detailsJson)
        {
            if (_auditLogger is null) return;
            await _auditLogger.LogAsync(new SecurityAuditEntry(
                EventType: eventType,
                Outcome: outcome,
                ActorUserId: actorUserId,
                ActorRole: actorRole,
                TenantId: tenantId,
                TargetEntityType: targetEntityType,
                TargetEntityId: targetEntityId,
                HttpMethod: "PRIVACY",
                Path: "/api/v1/privacy",
                StatusCode: statusCode,
                IpAddress: sourceIp,
                UserAgent: userAgent,
                CorrelationId: correlationId,
                DetailsJson: detailsJson));
        }

        private static PrivacyOperationResult<T> Fail<T>(int statusCode, string errorCode, string message) =>
            new(false, statusCode, errorCode, message);
    }
}
