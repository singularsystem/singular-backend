using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SingularSystem.Authorization;
using SingularSystem.Interfaces;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Services.TrialQuota;

namespace SingularSystem.Controllers
{
    [Authorize]
    [Route("api/v1/documents")]
    [ApiController]
    public class PDFController : BaseController
    {
        private readonly ILogger<PDFController> _logger;
        private readonly AppDbContext _appDbContext;
        private readonly NotificationService _notificationService;
        private readonly IPDFService _pdfService;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly ITrialQuotaService? _trialQuotaService;

        [ActivatorUtilitiesConstructor]
        public PDFController(
            ILogger<PDFController> logger,
            AppDbContext appDbContext,
            NotificationService notificationService,
            IPDFService pDFService,
            UserManager<ApplicationUser> userManager,
            ITrialQuotaService? trialQuotaService = null)
        {
            _logger = logger;
            _appDbContext = appDbContext;
            _notificationService = notificationService;
            _pdfService = pDFService;
            _userManager = userManager;
            _trialQuotaService = trialQuotaService;
        }

        private static string SanitizeFileName(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '-');

            return name.Replace(' ', '-');
        }

        private IActionResult InlinePdf(byte[] bytes, Guid documentId)
        {
            if (Response is not null)
            {
                Response.Headers["Content-Disposition"] = $"inline; filename=\"documento-{documentId}.pdf\"";
            }
            return File(bytes, "application/pdf");
        }

        private async Task<string?> ResolveTenantIdAsync(ApplicationUser? user = null)
        {
            if (user is not null)
            {
                return string.IsNullOrWhiteSpace(user.TenantId) ? user.Id : user.TenantId;
            }

            var tenantClaim = User?.FindFirst("tenant_id")?.Value;
            if (!string.IsNullOrWhiteSpace(tenantClaim))
            {
                return tenantClaim.Trim();
            }

            if (string.IsNullOrWhiteSpace(CurrentUserId))
            {
                return null;
            }

            var resolvedUser = await _userManager.FindByIdAsync(CurrentUserId);
            if (resolvedUser is null)
            {
                return null;
            }

            return string.IsNullOrWhiteSpace(resolvedUser.TenantId)
                ? resolvedUser.Id
                : resolvedUser.TenantId;
        }

        private async Task<IActionResult> ExecuteWithPdfTrialQuotaAsync(
            string? tenantId,
            string countingKey,
            Func<Task<(bool Succeeded, IActionResult Result)>> generateAction,
            CancellationToken cancellationToken)
        {
            TrialQuotaReservationResult? reservation = null;
            if (_trialQuotaService is not null && !string.IsNullOrWhiteSpace(tenantId))
            {
                reservation = await _trialQuotaService.ReserveAsync(
                    tenantId,
                    TrialOperationType.Pdf,
                    countingKey,
                    cancellationToken);

                if (!reservation.Allowed)
                {
                    var responseBody = reservation
                        .ToExceededException(TrialOperationType.Pdf)
                        .ToResponse();

                    return StatusCode(StatusCodes.Status403Forbidden, responseBody);
                }
            }

            var confirmed = false;
            try
            {
                var (succeeded, actionResult) = await generateAction();

                if (succeeded && reservation?.ReservationId is { } reservationId && _trialQuotaService is not null)
                {
                    try
                    {
                        await _trialQuotaService.ConfirmAsync(reservationId, CancellationToken.None);
                        confirmed = true;
                    }
                    catch (Exception ex)
                    {
                        // Falha de ConfirmAsync não falha a resposta: registra e entrega o PDF (Task 5.1)
                        _logger.LogWarning(
                            ex,
                            "Falha ao confirmar reserva de cota PDF ReservationId={ReservationId}. O PDF será entregue normalmente.",
                            reservationId);
                    }
                }

                return actionResult;
            }
            finally
            {
                if (!confirmed && reservation?.ReservationId is { } reservationId && _trialQuotaService is not null)
                {
                    await _trialQuotaService.ReleaseAsync(reservationId, CancellationToken.None);
                }
            }
        }

        private async Task<IActionResult> HandleDocumentAsync(
            Guid documentId,
            string? profile,
            bool download,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var parse = PdfProfileParser.Parse(profile);
                if (!parse.IsSuccess) return BadRequest(parse.ErrorMessage);

                var user = await _userManager.FindByIdAsync(CurrentUserId);
                if (user == null) return Unauthorized();
                var roles = await _userManager.GetRolesAsync(user);
                var tenantId = await ResolveTenantIdAsync(user);
                var countingKey = CountingKeyBuilder.NormalizeDocumentKey(documentId);

                return await ExecuteWithPdfTrialQuotaAsync(
                    tenantId,
                    countingKey,
                    async () =>
                    {
                        var result = await _pdfService.GeneratePdfForUser(documentId, parse.Profile, user, roles);

                        switch (result.Outcome)
                        {
                            case DocumentPdfOutcome.NotFound:
                                return (false, NotFound());
                            case DocumentPdfOutcome.Forbidden:
                                _logger.LogWarning("Acesso negado ao documento {DocumentId} para o usuário {UserId}",
                                                   documentId, user.Id);
                                return (false, StatusCode(StatusCodes.Status403Forbidden, DocumentAccessDenied.Body()));
                            default:
                                var fileResult = download
                                    ? File(result.Bytes!, "application/pdf",
                                           $"{SanitizeFileName(result.DocumentType ?? "documento")}-{documentId}.pdf")
                                    : InlinePdf(result.Bytes!, documentId);
                                return (true, fileResult);
                        }
                    },
                    cancellationToken);
            }
            catch (TrialQuotaExceededException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.ToResponse());
            }
            catch (IncompleteDocumentException ex) { return BadRequest(new ApiResponse<object> { Success = false, Message = ex.Message }); }
            catch (NotSupportedException ex) { return BadRequest(ex.Message); }
            catch (KeyNotFoundException)     { return NotFound(); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao gerar PDF do documento {DocumentId}", documentId);
                return StatusCode(500, "Erro interno ao gerar PDF.");
            }
        }

        [HttpGet("{documentId}/pdf")]
        [SingularSystem.Filters.ClinicalAccessAudited("ClinicalPdf", "documentId")]
        public Task<IActionResult> ViewDocumentPdf(Guid documentId, [FromQuery] string? profile = null, CancellationToken cancellationToken = default)
            => HandleDocumentAsync(documentId, profile, download: false, cancellationToken);

        [HttpGet("{documentId}/download")]
        [SingularSystem.Filters.ClinicalAccessAudited("ClinicalPdfDownload", "documentId")]
        public Task<IActionResult> DownloadDocument(Guid documentId, [FromQuery] string? profile = null, CancellationToken cancellationToken = default)
            => HandleDocumentAsync(documentId, profile, download: true, cancellationToken);

        private async Task<(bool Allowed, IActionResult? ErrorResult, ApplicationUser? User, string State, string City)> ResolveManagementListScopeAsync(
            string state,
            string city)
        {
            if (string.IsNullOrWhiteSpace(CurrentUserId))
            {
                return (false, Unauthorized(), null, string.Empty, string.Empty);
            }

            var user = await _userManager.FindByIdAsync(CurrentUserId);
            if (user == null)
            {
                return (false, Unauthorized(), null, string.Empty, string.Empty);
            }

            var roles = await _userManager.GetRolesAsync(user);
            var isAdmin = roles.Contains("Admin");
            var isPrivatePlan = TenantContext?.IsPrivatePlan == true;

            if (!isPrivatePlan && !isAdmin)
            {
                if (user.SchoolID.HasValue && (string.IsNullOrWhiteSpace(user.City) || string.IsNullOrWhiteSpace(user.State)))
                {
                    var userSchool = await _appDbContext.Schools.FindAsync(user.SchoolID.Value);
                    if (userSchool != null)
                    {
                        if (string.IsNullOrWhiteSpace(user.City)) user.City = userSchool.City;
                        if (string.IsNullOrWhiteSpace(user.State)) user.State = userSchool.State;
                    }
                }

                if (string.IsNullOrWhiteSpace(user.State) || string.IsNullOrWhiteSpace(user.City))
                {
                    return (
                        false,
                        StatusCode(StatusCodes.Status403Forbidden, new ApiResponse<object>
                        {
                            Success = false,
                            Message = "Usuário sem escopo geográfico configurado para acessar este relatório."
                        }),
                        user,
                        string.Empty,
                        string.Empty);
                }

                return (true, null, user, user.State, user.City);
            }

            return (true, null, user, state, city);
        }

        private async Task<IActionResult> HandleStudentsListAsync(
            string state,
            string city,
            string schoolID,
            string serie,
            bool download,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var scope = await ResolveManagementListScopeAsync(state, city);
                if (!scope.Allowed) return scope.ErrorResult!;
                state = scope.State;
                city = scope.City;

                var tenantId = await ResolveTenantIdAsync(scope.User);
                var countingKey = CountingKeyBuilder.NormalizeManagementListKey("students", new Dictionary<string, string?>
                {
                    ["state"] = state,
                    ["city"] = city,
                    ["schoolID"] = schoolID,
                    ["serie"] = serie
                });

                return await ExecuteWithPdfTrialQuotaAsync(
                    tenantId,
                    countingKey,
                    async () =>
                    {
                        var bytes = await _pdfService.GenerateStudentsPdf(state, city, schoolID, serie);
                        if (download)
                        {
                            return (true, File(bytes, "application/pdf", "Lista_Estudantes_Singular.pdf"));
                        }

                        if (Response is not null)
                        {
                            Response.Headers["Content-Disposition"] = "inline; filename=\"Lista_Estudantes_Singular.pdf\"";
                        }
                        return (true, File(bytes, "application/pdf"));
                    },
                    cancellationToken);
            }
            catch (TrialQuotaExceededException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.ToResponse());
            }
            catch (KeyNotFoundException)
            {
                return NotFound();
            }
            catch (NotSupportedException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao gerar PDF de estudantes");
                return StatusCode(500, "Erro interno ao gerar PDF.");
            }
        }

        [HttpGet("students/pdf")]
        [SingularSystem.Filters.ClinicalAccessAudited("StudentsListPdf")]
        public Task<IActionResult> ViewStudentsList(
            [FromQuery] string state = "",
            [FromQuery] string city = "",
            [FromQuery] string schoolID = "",
            [FromQuery] string serie = "",
            CancellationToken cancellationToken = default)
            => HandleStudentsListAsync(state, city, schoolID, serie, download: false, cancellationToken);

        [HttpGet("students/download")]
        [SingularSystem.Filters.ClinicalAccessAudited("StudentsListPdfDownload")]
        public Task<IActionResult> DownloadStudentsList(
            [FromQuery] string state = "",
            [FromQuery] string city = "",
            [FromQuery] string schoolID = "",
            [FromQuery] string serie = "",
            CancellationToken cancellationToken = default)
            => HandleStudentsListAsync(state, city, schoolID, serie, download: true, cancellationToken);

        private async Task<IActionResult> HandleReportsAEEListAsync(
            string state,
            string city,
            string schoolID,
            string disability,
            string disorder,
            bool download,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var scope = await ResolveManagementListScopeAsync(state, city);
                if (!scope.Allowed) return scope.ErrorResult!;
                state = scope.State;
                city = scope.City;

                var tenantId = await ResolveTenantIdAsync(scope.User);
                var countingKey = CountingKeyBuilder.NormalizeManagementListKey("reports-aee", new Dictionary<string, string?>
                {
                    ["state"] = state,
                    ["city"] = city,
                    ["schoolID"] = schoolID,
                    ["disability"] = disability,
                    ["disorder"] = disorder
                });

                return await ExecuteWithPdfTrialQuotaAsync(
                    tenantId,
                    countingKey,
                    async () =>
                    {
                        var bytes = await _pdfService.GenerateReportsAEEPdf(state, city, schoolID, disability, disorder);
                        if (download)
                        {
                            return (true, File(bytes, "application/pdf", "Relatorio_Geral_Singular.pdf"));
                        }

                        if (Response is not null)
                        {
                            Response.Headers["Content-Disposition"] = "inline; filename=\"Relatorio_Geral_Singular.pdf\"";
                        }
                        return (true, File(bytes, "application/pdf"));
                    },
                    cancellationToken);
            }
            catch (TrialQuotaExceededException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.ToResponse());
            }
            catch (KeyNotFoundException)
            {
                return NotFound();
            }
            catch (NotSupportedException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao gerar PDF de relatórios AEE");
                return StatusCode(500, "Erro interno ao gerar PDF.");
            }
        }

        [Authorize(Policy = "ReportAeeAccess")]
        [HttpGet("reports-aee/pdf")]
        [SingularSystem.Filters.ClinicalAccessAudited("ReportsAeePdf")]
        public Task<IActionResult> ViewReportsAEEList(
            [FromQuery] string state = "",
            [FromQuery] string city = "",
            [FromQuery] string schoolID = "",
            [FromQuery] string disability = "",
            [FromQuery] string disorder = "",
            CancellationToken cancellationToken = default)
            => HandleReportsAEEListAsync(state, city, schoolID, disability, disorder, download: false, cancellationToken);

        [Authorize(Policy = "ReportAeeAccess")]
        [HttpGet("reports-aee/download")]
        [SingularSystem.Filters.ClinicalAccessAudited("ReportsAeePdfDownload")]
        public Task<IActionResult> DownloadReportsAEEList(
            [FromQuery] string state = "",
            [FromQuery] string city = "",
            [FromQuery] string schoolID = "",
            [FromQuery] string disability = "",
            [FromQuery] string disorder = "",
            CancellationToken cancellationToken = default)
            => HandleReportsAEEListAsync(state, city, schoolID, disability, disorder, download: true, cancellationToken);

        private async Task<IActionResult> HandleCaseStudiesTrackingListAsync(
            string state,
            string city,
            string schoolID,
            string searchTerm,
            string status,
            int? year,
            int? month,
            bool download,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var scope = await ResolveManagementListScopeAsync(state, city);
                if (!scope.Allowed) return scope.ErrorResult!;
                state = scope.State;
                city = scope.City;
                var user = scope.User;

                var tenantId = await ResolveTenantIdAsync(user);
                var countingKey = CountingKeyBuilder.NormalizeManagementListKey("case-studies-tracking", new Dictionary<string, string?>
                {
                    ["state"] = state,
                    ["city"] = city,
                    ["schoolID"] = schoolID,
                    ["searchTerm"] = searchTerm,
                    ["status"] = status,
                    ["year"] = year?.ToString(),
                    ["month"] = month?.ToString()
                });

                return await ExecuteWithPdfTrialQuotaAsync(
                    tenantId,
                    countingKey,
                    async () =>
                    {
                        var bytes = await _pdfService.GenerateCaseStudiesTrackingPdf(state, city, schoolID, searchTerm, status, year, month);
                        if (download)
                        {
                            return (true, File(bytes, "application/pdf", "Acompanhamento_Estudos_Caso.pdf"));
                        }

                        if (Response is not null)
                        {
                            Response.Headers["Content-Disposition"] = "inline; filename=\"Acompanhamento_Estudos_Caso.pdf\"";
                        }
                        return (true, File(bytes, "application/pdf"));
                    },
                    cancellationToken);
            }
            catch (TrialQuotaExceededException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.ToResponse());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao gerar PDF de acompanhamento de estudos de caso");
                return StatusCode(500, "Erro interno ao gerar PDF.");
            }
        }

        [HttpGet("case-studies-tracking/pdf")]
        public Task<IActionResult> ViewCaseStudiesTrackingList(
            [FromQuery] string state = "",
            [FromQuery] string city = "",
            [FromQuery] string schoolID = "",
            [FromQuery] string searchTerm = "",
            [FromQuery] string status = "",
            [FromQuery] int? year = null,
            [FromQuery] int? month = null,
            CancellationToken cancellationToken = default)
            => HandleCaseStudiesTrackingListAsync(state, city, schoolID, searchTerm, status, year, month, download: false, cancellationToken);

        [HttpGet("case-studies-tracking/download")]
        public Task<IActionResult> DownloadCaseStudiesTrackingList(
            [FromQuery] string state = "",
            [FromQuery] string city = "",
            [FromQuery] string schoolID = "",
            [FromQuery] string searchTerm = "",
            [FromQuery] string status = "",
            [FromQuery] int? year = null,
            [FromQuery] int? month = null,
            CancellationToken cancellationToken = default)
            => HandleCaseStudiesTrackingListAsync(state, city, schoolID, searchTerm, status, year, month, download: true, cancellationToken);

        private async Task<IActionResult> HandleBiopsychosocialTrackingListAsync(
            string state,
            string city,
            string schoolID,
            string searchTerm,
            string status,
            string pendingProfessional,
            int? year,
            int? month,
            bool download,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var scope = await ResolveManagementListScopeAsync(state, city);
                if (!scope.Allowed) return scope.ErrorResult!;
                state = scope.State;
                city = scope.City;
                var user = scope.User;

                var tenantId = await ResolveTenantIdAsync(user);
                var countingKey = CountingKeyBuilder.NormalizeManagementListKey("biopsychosocial-tracking", new Dictionary<string, string?>
                {
                    ["state"] = state,
                    ["city"] = city,
                    ["schoolID"] = schoolID,
                    ["searchTerm"] = searchTerm,
                    ["status"] = status,
                    ["pendingProfessional"] = pendingProfessional,
                    ["year"] = year?.ToString(),
                    ["month"] = month?.ToString()
                });

                return await ExecuteWithPdfTrialQuotaAsync(
                    tenantId,
                    countingKey,
                    async () =>
                    {
                        var bytes = await _pdfService.GenerateBiopsychosocialTrackingPdf(state, city, schoolID, searchTerm, status, pendingProfessional, year, month);
                        if (download)
                        {
                            return (true, File(bytes, "application/pdf", "Acompanhamento_Biopsicossocial.pdf"));
                        }

                        if (Response is not null)
                        {
                            Response.Headers["Content-Disposition"] = "inline; filename=\"Acompanhamento_Biopsicossocial.pdf\"";
                        }
                        return (true, File(bytes, "application/pdf"));
                    },
                    cancellationToken);
            }
            catch (TrialQuotaExceededException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.ToResponse());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao gerar PDF de acompanhamento biopsicossocial");
                return StatusCode(500, "Erro interno ao gerar PDF.");
            }
        }

        [PlanFeatureAuthorize("Empresa", "Publico")]
        [HttpGet("biopsychosocial-tracking/pdf")]
        public Task<IActionResult> ViewBiopsychosocialTrackingList(
            [FromQuery] string state = "",
            [FromQuery] string city = "",
            [FromQuery] string schoolID = "",
            [FromQuery] string searchTerm = "",
            [FromQuery] string status = "",
            [FromQuery] string pendingProfessional = "",
            [FromQuery] int? year = null,
            [FromQuery] int? month = null,
            CancellationToken cancellationToken = default)
            => HandleBiopsychosocialTrackingListAsync(state, city, schoolID, searchTerm, status, pendingProfessional, year, month, download: false, cancellationToken);

        [PlanFeatureAuthorize("Empresa", "Publico")]
        [HttpGet("biopsychosocial-tracking/download")]
        public Task<IActionResult> DownloadBiopsychosocialTrackingList(
            [FromQuery] string state = "",
            [FromQuery] string city = "",
            [FromQuery] string schoolID = "",
            [FromQuery] string searchTerm = "",
            [FromQuery] string status = "",
            [FromQuery] string pendingProfessional = "",
            [FromQuery] int? year = null,
            [FromQuery] int? month = null,
            CancellationToken cancellationToken = default)
            => HandleBiopsychosocialTrackingListAsync(state, city, schoolID, searchTerm, status, pendingProfessional, year, month, download: true, cancellationToken);
    }
}
