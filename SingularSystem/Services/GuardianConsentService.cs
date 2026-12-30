using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SingularSystem.Domain.Access;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Privacy;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    public sealed class GuardianConsentService : IGuardianConsentService
    {
        private readonly AppDbContext _db;
        private readonly IClinicalAccessGuard _accessGuard;
        private readonly ISecurityAuditLogger? _auditLogger;
        private readonly IConfiguration? _configuration;

        public GuardianConsentService(
            AppDbContext db,
            IClinicalAccessGuard accessGuard,
            ISecurityAuditLogger? auditLogger = null,
            IConfiguration? configuration = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _accessGuard = accessGuard ?? throw new ArgumentNullException(nameof(accessGuard));
            _auditLogger = auditLogger;
            _configuration = configuration;
        }

        public async Task<PrivacyOperationResult<GuardianConsentDto>> RecordConsentAsync(
            ClaimsPrincipal caller,
            Guid studentId,
            RecordGuardianConsentRequest request,
            string? sourceIp,
            string? userAgent,
            string? correlationId,
            CancellationToken cancellationToken = default)
        {
            if (request is null)
                return Fail<GuardianConsentDto>(400, "INVALID_REQUEST", "Dados de consentimento inválidos.");

            var access = await _accessGuard.AuthorizeStudentAsync(caller, studentId, ignoreQueryFilters: true, ct: cancellationToken);
            if (!access.IsAllowed || access.Student is null || access.User is null)
            {
                return Fail<GuardianConsentDto>(
                    access.StatusCode,
                    access.StatusCode == 404 ? "STUDENT_NOT_FOUND" : "FORBIDDEN",
                    access.ErrorMessage ?? "Acesso negado.");
            }

            var legalBasis = request.LegalBasis?.Trim() ?? string.Empty;
            if (!GuardianLegalBases.Allowed.Contains(legalBasis))
            {
                return Fail<GuardianConsentDto>(
                    400,
                    "INVALID_LEGAL_BASIS",
                    $"Base legal inválida. Valores permitidos: {string.Join(", ", GuardianLegalBases.Allowed)}.");
            }

            var guardianName = request.GuardianName?.Trim() ?? string.Empty;
            if (guardianName.Length < 3 || guardianName.Length > 200)
                return Fail<GuardianConsentDto>(400, "INVALID_GUARDIAN_NAME", "Nome do responsável deve ter entre 3 e 200 caracteres.");

            var relationship = request.GuardianRelationship?.Trim() ?? string.Empty;
            if (relationship.Length < 2 || relationship.Length > 64)
                return Fail<GuardianConsentDto>(400, "INVALID_RELATIONSHIP", "Vínculo com o titular deve ter entre 2 e 64 caracteres.");

            var docDigits = NormalizeDocument(request.GuardianDocument);
            if (docDigits.Length < 5 || docDigits.Length > 20)
                return Fail<GuardianConsentDto>(400, "INVALID_GUARDIAN_DOCUMENT", "Documento do responsável inválido.");

            var termVersion = string.IsNullOrWhiteSpace(request.ConsentTermVersion)
                ? (_configuration?["Legal:TermVersion"] ?? "1")
                : request.ConsentTermVersion.Trim();
            if (termVersion.Length > 32)
                termVersion = termVersion[..32];

            if (request.EvidenceAttachmentId.HasValue)
            {
                var belongs = await _db.Attachments.AsNoTracking()
                    .AnyAsync(a => a.ID == request.EvidenceAttachmentId.Value && a.StudentID == studentId, cancellationToken);
                if (!belongs)
                {
                    return Fail<GuardianConsentDto>(400, "INVALID_EVIDENCE_ATTACHMENT", "O anexo de evidência informado não pertence a este aluno.");
                }
            }

            var pepper = _configuration?["Privacy:DocumentHashPepper"] ?? string.Empty;
            var docHash = ComputeDocumentHash(docDigits, studentId, pepper);

            var record = new GuardianConsentRecord
            {
                Id = Guid.NewGuid(),
                StudentId = studentId,
                TenantId = access.Student.TenantId,
                LegalBasis = legalBasis,
                GuardianName = guardianName,
                GuardianRelationship = relationship,
                GuardianDocumentHash = docHash,
                ConsentTermVersion = termVersion,
                GrantedAtUtc = DateTime.UtcNow,
                EvidenceAttachmentId = request.EvidenceAttachmentId,
                RecordedByUserId = access.User.Id,
                RecordedFromIp = sourceIp
            };

            _db.GuardianConsentRecords.Add(record);
            await _db.SaveChangesAsync(cancellationToken);

            await LogAuditAsync(
                eventType: "GuardianConsentGranted",
                outcome: "Success",
                actorUserId: access.User.Id,
                actorRole: string.Join(",", access.Roles),
                tenantId: access.Student.TenantId,
                targetEntityId: record.Id.ToString(),
                statusCode: 201,
                sourceIp: sourceIp,
                userAgent: userAgent,
                correlationId: correlationId,
                detailsJson: JsonSerializer.Serialize(new { studentId, legalBasis, termVersion }));

            return new PrivacyOperationResult<GuardianConsentDto>(
                true,
                201,
                null,
                "Consentimento/base legal registrado com sucesso.",
                Map(record));
        }

        public async Task<PrivacyOperationResult<IReadOnlyList<GuardianConsentDto>>> ListByStudentAsync(
            ClaimsPrincipal caller,
            Guid studentId,
            CancellationToken cancellationToken = default)
        {
            var access = await _accessGuard.AuthorizeStudentAsync(caller, studentId, ignoreQueryFilters: true, ct: cancellationToken);
            if (!access.IsAllowed || access.Student is null)
            {
                return Fail<IReadOnlyList<GuardianConsentDto>>(
                    access.StatusCode,
                    access.StatusCode == 404 ? "STUDENT_NOT_FOUND" : "FORBIDDEN",
                    access.ErrorMessage ?? "Acesso negado.");
            }

            var records = await _db.GuardianConsentRecords
                .AsNoTracking()
                .Where(c => c.StudentId == studentId)
                .OrderByDescending(c => c.GrantedAtUtc)
                .ToListAsync(cancellationToken);

            return new PrivacyOperationResult<IReadOnlyList<GuardianConsentDto>>(
                true,
                200,
                null,
                "Registros de consentimento recuperados.",
                records.Select(Map).ToList());
        }

        public async Task<PrivacyOperationResult<GuardianConsentDto>> RevokeConsentAsync(
            ClaimsPrincipal caller,
            Guid consentId,
            RevokeGuardianConsentRequest request,
            string? sourceIp,
            string? userAgent,
            string? correlationId,
            CancellationToken cancellationToken = default)
        {
            var reason = request?.Reason?.Trim() ?? string.Empty;
            if (reason.Length < 5 || reason.Length > 500)
                return Fail<GuardianConsentDto>(400, "REASON_REQUIRED", "Motivo da revogação deve ter entre 5 e 500 caracteres.");

            var record = await _db.GuardianConsentRecords.FirstOrDefaultAsync(c => c.Id == consentId, cancellationToken);
            if (record is null)
                return Fail<GuardianConsentDto>(404, "CONSENT_NOT_FOUND", "Registro de consentimento não encontrado.");

            var access = await _accessGuard.AuthorizeStudentAsync(caller, record.StudentId, ignoreQueryFilters: true, ct: cancellationToken);
            if (!access.IsAllowed || access.User is null)
            {
                return Fail<GuardianConsentDto>(
                    access.StatusCode,
                    access.StatusCode == 404 ? "STUDENT_NOT_FOUND" : "FORBIDDEN",
                    access.ErrorMessage ?? "Acesso negado.");
            }

            if (record.RevokedAtUtc.HasValue)
                return Fail<GuardianConsentDto>(409, "CONSENT_ALREADY_REVOKED", "Este consentimento já foi revogado.");

            record.RevokedAtUtc = DateTime.UtcNow;
            record.RevocationReason = reason;
            await _db.SaveChangesAsync(cancellationToken);

            await LogAuditAsync(
                eventType: "GuardianConsentRevoked",
                outcome: "Success",
                actorUserId: access.User.Id,
                actorRole: string.Join(",", access.Roles),
                tenantId: record.TenantId,
                targetEntityId: record.Id.ToString(),
                statusCode: 200,
                sourceIp: sourceIp,
                userAgent: userAgent,
                correlationId: correlationId,
                detailsJson: JsonSerializer.Serialize(new { studentId = record.StudentId, legalBasis = record.LegalBasis }));

            return new PrivacyOperationResult<GuardianConsentDto>(
                true,
                200,
                null,
                "Consentimento revogado com sucesso.",
                Map(record));
        }

        public static string ComputeDocumentHash(string normalizedDigits, Guid studentId, string pepper)
        {
            var payload = $"{pepper}|{studentId:N}|{normalizedDigits}";
            var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
            return Convert.ToHexString(hashBytes).ToLowerInvariant();
        }

        private static string NormalizeDocument(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            return new string(raw.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        }

        private static GuardianConsentDto Map(GuardianConsentRecord r) =>
            new(
                r.Id,
                r.StudentId,
                r.LegalBasis,
                r.GuardianName,
                r.GuardianRelationship,
                r.GuardianDocumentHash.Length >= 8 ? r.GuardianDocumentHash[..8] + "…" : "…",
                r.ConsentTermVersion,
                r.GrantedAtUtc,
                r.RevokedAtUtc,
                r.RevocationReason,
                r.EvidenceAttachmentId,
                r.RecordedByUserId);

        private async Task LogAuditAsync(
            string eventType,
            string outcome,
            string actorUserId,
            string actorRole,
            string? tenantId,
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
                TargetEntityType: nameof(GuardianConsentRecord),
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
