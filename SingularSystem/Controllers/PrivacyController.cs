using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SingularSystem.Domain.Privacy;
using SingularSystem.Models;

namespace SingularSystem.Controllers
{
    [ApiController]
    [Route("api/v1/privacy")]
    [Authorize]
    public sealed class PrivacyController : ControllerBase
    {
        private readonly IGuardianConsentService _consentService;
        private readonly IDsarService _dsarService;

        public PrivacyController(
            IGuardianConsentService consentService,
            IDsarService dsarService)
        {
            _consentService = consentService ?? throw new ArgumentNullException(nameof(consentService));
            _dsarService = dsarService ?? throw new ArgumentNullException(nameof(dsarService));
        }

        [HttpGet("students/{studentId:guid}/consents")]
        public async Task<IActionResult> ListStudentConsents(Guid studentId, CancellationToken cancellationToken)
        {
            var result = await _consentService.ListByStudentAsync(User, studentId, cancellationToken);
            return ToActionResult(result);
        }

        [HttpPost("students/{studentId:guid}/consents")]
        public async Task<IActionResult> RecordStudentConsent(
            Guid studentId,
            [FromBody] RecordGuardianConsentRequest request,
            CancellationToken cancellationToken)
        {
            var result = await _consentService.RecordConsentAsync(
                User,
                studentId,
                request,
                HttpContext?.Connection?.RemoteIpAddress?.ToString(),
                HttpContext?.Request?.Headers.UserAgent.ToString(),
                HttpContext?.TraceIdentifier,
                cancellationToken);
            return ToActionResult(result);
        }

        [HttpPost("consents/{consentId:guid}/revoke")]
        public async Task<IActionResult> RevokeConsent(
            Guid consentId,
            [FromBody] RevokeGuardianConsentRequest request,
            CancellationToken cancellationToken)
        {
            var result = await _consentService.RevokeConsentAsync(
                User,
                consentId,
                request,
                HttpContext?.Connection?.RemoteIpAddress?.ToString(),
                HttpContext?.Request?.Headers.UserAgent.ToString(),
                HttpContext?.TraceIdentifier,
                cancellationToken);
            return ToActionResult(result);
        }

        [HttpGet("students/{studentId:guid}/export")]
        public async Task<IActionResult> ExportStudentData(
            Guid studentId,
            [FromQuery] string format = "json",
            CancellationToken cancellationToken = default)
        {
            var result = await _dsarService.ExportStudentDataPackageAsync(
                User,
                studentId,
                HttpContext?.Connection?.RemoteIpAddress?.ToString(),
                HttpContext?.Request?.Headers.UserAgent.ToString(),
                HttpContext?.TraceIdentifier,
                cancellationToken);

            if (!result.Success || result.Data is null)
                return ToActionResult(result);

            if (string.Equals(format, "zip", StringComparison.OrdinalIgnoreCase))
            {
                var zipBytes = _dsarService.BuildZipPackage(result.Data);
                return File(zipBytes, "application/zip", $"lgpd-aluno-{studentId:N}.zip");
            }

            return Ok(new ApiResponse<DsarStudentExportPackage>
            {
                Success = true,
                Message = result.Message,
                Data = result.Data
            });
        }

        [HttpPost("students/{studentId:guid}/erase")]
        [Authorize(Roles = "Admin,SchoolAdmin,AutonomousProfessional,MunicipalManager,Coordinator")]
        public async Task<IActionResult> EraseAndAnonymizeStudent(
            Guid studentId,
            [FromBody] DsarErasureRequest request,
            CancellationToken cancellationToken)
        {
            var result = await _dsarService.AnonymizeAndEraseStudentAsync(
                User,
                studentId,
                request,
                HttpContext?.Connection?.RemoteIpAddress?.ToString(),
                HttpContext?.Request?.Headers.UserAgent.ToString(),
                HttpContext?.TraceIdentifier,
                cancellationToken);
            return ToActionResult(result);
        }

        [HttpGet("me/export")]
        public async Task<IActionResult> ExportMyData(CancellationToken cancellationToken)
        {
            var result = await _dsarService.ExportCurrentUserDataAsync(
                User,
                HttpContext?.Connection?.RemoteIpAddress?.ToString(),
                HttpContext?.Request?.Headers.UserAgent.ToString(),
                HttpContext?.TraceIdentifier,
                cancellationToken);
            return ToActionResult(result);
        }

        private IActionResult ToActionResult<T>(PrivacyOperationResult<T> result)
        {
            if (result.Success)
            {
                return StatusCode(result.StatusCode, new ApiResponse<T>
                {
                    Success = true,
                    Message = result.Message,
                    Data = result.Data
                });
            }

            return StatusCode(result.StatusCode, new ApiResponse<object>
            {
                Success = false,
                ErrorCode = result.ErrorCode,
                Message = result.Message
            });
        }
    }
}
