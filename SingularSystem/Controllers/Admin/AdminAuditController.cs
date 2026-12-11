using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SingularSystem.Domain.Audit;
using SingularSystem.Models;

namespace SingularSystem.Controllers.Admin
{
    public sealed record AdminAuditPageDto(
        IReadOnlyList<AdminAuditEventDto> Items,
        int Total,
        int Page,
        int PageSize,
        string RetentionPolicy);

    [ApiController]
    [Authorize(Policy = "AdminOnly")]
    [Route("api/v1/admin/audit")]
    public sealed class AdminAuditController : ControllerBase
    {
        public const int DefaultPageSize = 50;
        public const int MaxPageSize = 50;

        private readonly IAdminAuditService _auditService;

        public AdminAuditController(IAdminAuditService auditService)
        {
            _auditService = auditService ?? throw new ArgumentNullException(nameof(auditService));
        }

        [HttpGet]
        public async Task<IActionResult> Query(
            [FromQuery] string? tenantId = null,
            [FromQuery] string? actorUserId = null,
            [FromQuery] string? action = null,
            [FromQuery] DateTime? fromUtc = null,
            [FromQuery] DateTime? toUtc = null,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = DefaultPageSize,
            CancellationToken cancellationToken = default)
        {
            if (page < 1)
            {
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Parâmetro inválido: 'page' deve ser maior ou igual a 1.",
                    ErrorCode = "INVALID_PAGE",
                    Data = new { invalidParameter = "page" }
                });
            }

            if (pageSize < 1 || pageSize > MaxPageSize)
            {
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = $"Parâmetro inválido: 'pageSize' deve estar entre 1 e {MaxPageSize}.",
                    ErrorCode = "INVALID_PAGE_SIZE",
                    Data = new { invalidParameter = "pageSize" }
                });
            }

            if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value > toUtc.Value)
            {
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Parâmetro inválido: 'fromUtc' não pode ser posterior a 'toUtc'.",
                    ErrorCode = "INVALID_DATE_RANGE",
                    Data = new { invalidParameter = "fromUtc" }
                });
            }

            var (items, total) = await _auditService.QueryAsync(
                tenantId,
                actorUserId,
                action,
                fromUtc,
                toUtc,
                page,
                pageSize,
                cancellationToken);

            var payload = new AdminAuditPageDto(
                Items: items,
                Total: total,
                Page: page,
                PageSize: pageSize,
                RetentionPolicy: IAdminAuditService.DefaultRetentionPolicy);

            return Ok(new ApiResponse<AdminAuditPageDto>
            {
                Success = true,
                Message = "Eventos de auditoria recuperados com sucesso.",
                Data = payload,
                Total = total
            });
        }
    }
}
