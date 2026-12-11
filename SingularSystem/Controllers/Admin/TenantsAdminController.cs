using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Filters;
using SingularSystem.Models;

namespace SingularSystem.Controllers.Admin
{
    public sealed record TenantsPageDto(
        IReadOnlyList<TenantListItem> Items,
        int Total,
        int Page,
        int PageSize);

    public sealed record CreateTenantHttpRequest(
        string? Email,
        string? BuyerName,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] PlanType PlanType,
        DateTime StartDate,
        DateTime? EndDate,
        int? QuotaDocuments,
        int? MaxUsers,
        string? Reason);

    public sealed record ChangePlanHttpRequest(
        [property: JsonConverter(typeof(JsonStringEnumConverter))] PlanType NewPlanType,
        int? QuotaDocuments,
        int? MaxUsers,
        string? Reason,
        Guid? ConcurrencyStamp);

    public sealed record ChangeQuotaHttpRequest(
        int QuotaDocuments,
        int MaxUsers,
        string? Reason,
        Guid? ConcurrencyStamp);

    public sealed record ExtendHttpRequest(
        DateTime NewEndDate,
        string? Reason,
        Guid? ConcurrencyStamp);

    public sealed record StatusActionHttpRequest(
        string? Reason,
        Guid? ConcurrencyStamp,
        DateTime? NewEndDate = null);

    [ApiController]
    [Authorize(Policy = "AdminOnly")]
    [Route("api/v1/admin/tenants")]
    public sealed class TenantsAdminController : ControllerBase
    {
        public const int DefaultPageSize = 50;
        public const int MaxPageSize = 50;

        private readonly IPlatformTenantReader _reader;
        private readonly IAdminSubscriptionService? _subscriptionService;

        public TenantsAdminController(
            IPlatformTenantReader reader,
            IAdminSubscriptionService? subscriptionService = null)
        {
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            _subscriptionService = subscriptionService;
        }

        [HttpGet]
        public async Task<IActionResult> List(
            [FromQuery] string? plan = null,
            [FromQuery] string? status = null,
            [FromQuery] string? search = null,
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

            PlanType? parsedPlan = null;
            if (!string.IsNullOrWhiteSpace(plan))
            {
                if (!Enum.TryParse<PlanType>(plan.Trim(), ignoreCase: true, out var p) ||
                    !Enum.IsDefined(typeof(PlanType), p))
                {
                    return BadRequest(new ApiResponse<object>
                    {
                        Success = false,
                        Message = $"Parâmetro inválido: 'plan' ('{plan}') não é válido.",
                        ErrorCode = "INVALID_PLAN_FILTER",
                        Data = new { invalidParameter = "plan" }
                    });
                }
                parsedPlan = p;
            }

            SubscriptionStatus? parsedStatus = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<SubscriptionStatus>(status.Trim(), ignoreCase: true, out var s) ||
                    !Enum.IsDefined(typeof(SubscriptionStatus), s))
                {
                    return BadRequest(new ApiResponse<object>
                    {
                        Success = false,
                        Message = $"Parâmetro inválido: 'status' ('{status}') não é válido.",
                        ErrorCode = "INVALID_STATUS_FILTER",
                        Data = new { invalidParameter = "status" }
                    });
                }
                parsedStatus = s;
            }

            var (items, total) = await _reader.ListAsync(
                parsedPlan,
                parsedStatus,
                search,
                page,
                pageSize,
                cancellationToken);

            var data = new TenantsPageDto(items, total, page, pageSize);
            return Ok(new ApiResponse<TenantsPageDto>
            {
                Success = true,
                Message = "Tenants recuperados com sucesso.",
                Data = data,
                Total = total
            });
        }

        [HttpGet("{tenantId}")]
        public async Task<IActionResult> GetDetail(
            string tenantId,
            CancellationToken cancellationToken = default)
        {
            var detail = await _reader.GetDetailAsync(tenantId, cancellationToken);
            if (detail is null)
            {
                return NotFound(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Tenant não encontrado.",
                    ErrorCode = "TENANT_NOT_FOUND"
                });
            }

            return Ok(new ApiResponse<TenantDetail>
            {
                Success = true,
                Message = "Detalhe do tenant recuperado com sucesso.",
                Data = detail
            });
        }

        [HttpPost]
        [ServiceFilter(typeof(IdempotencyActionFilter))]
        public Task<IActionResult> Create(
            [FromBody] CreateTenantHttpRequest body,
            CancellationToken cancellationToken = default)
        {
            return ExecuteAsync(async (svc, actorId, correlationId) =>
            {
                var req = new CreateTenantRequest(
                    Email: body.Email ?? string.Empty,
                    BuyerName: body.BuyerName ?? string.Empty,
                    PlanType: body.PlanType,
                    StartDate: body.StartDate,
                    EndDate: body.EndDate,
                    QuotaDocuments: body.QuotaDocuments,
                    MaxUsers: body.MaxUsers,
                    Reason: body.Reason ?? string.Empty);

                var res = await svc.CreateAsync(req, actorId, correlationId, cancellationToken);
                return StatusCode(StatusCodes.Status201Created, new ApiResponse<AdminOperationResult>
                {
                    Success = true,
                    Message = "Assinatura criada com sucesso.",
                    Data = res
                });
            });
        }

        [HttpPost("{tenantId}/subscription/change-plan")]
        [ServiceFilter(typeof(IdempotencyActionFilter))]
        public Task<IActionResult> ChangePlan(
            string tenantId,
            [FromBody] ChangePlanHttpRequest body,
            CancellationToken cancellationToken = default)
        {
            if (MissingStamp(body.ConcurrencyStamp, out var missingResult))
            {
                return Task.FromResult(missingResult);
            }

            return ExecuteAsync(async (svc, actorId, correlationId) =>
            {
                var req = new ChangePlanRequest(
                    NewPlanType: body.NewPlanType,
                    QuotaDocuments: body.QuotaDocuments,
                    MaxUsers: body.MaxUsers,
                    Reason: body.Reason ?? string.Empty,
                    ConcurrencyStamp: body.ConcurrencyStamp!.Value);

                var res = await svc.ChangePlanAsync(tenantId, req, actorId, correlationId, cancellationToken);
                return Ok(new ApiResponse<AdminOperationResult>
                {
                    Success = true,
                    Message = "Plano alterado com sucesso.",
                    Data = res
                });
            });
        }

        [HttpPut("{tenantId}/subscription/quota")]
        [ServiceFilter(typeof(IdempotencyActionFilter))]
        public Task<IActionResult> ChangeQuota(
            string tenantId,
            [FromBody] ChangeQuotaHttpRequest body,
            CancellationToken cancellationToken = default)
        {
            if (MissingStamp(body.ConcurrencyStamp, out var missingResult))
            {
                return Task.FromResult(missingResult);
            }

            return ExecuteAsync(async (svc, actorId, correlationId) =>
            {
                var req = new ChangeQuotaRequest(
                    QuotaDocuments: body.QuotaDocuments,
                    MaxUsers: body.MaxUsers,
                    Reason: body.Reason ?? string.Empty,
                    ConcurrencyStamp: body.ConcurrencyStamp!.Value);

                var res = await svc.ChangeQuotaAsync(tenantId, req, actorId, correlationId, cancellationToken);
                return Ok(new ApiResponse<AdminOperationResult>
                {
                    Success = true,
                    Message = "Cota atualizada com sucesso.",
                    Data = res
                });
            });
        }

        [HttpPost("{tenantId}/subscription/suspend")]
        [ServiceFilter(typeof(IdempotencyActionFilter))]
        public Task<IActionResult> Suspend(
            string tenantId,
            [FromBody] StatusActionHttpRequest body,
            CancellationToken cancellationToken = default)
        {
            if (MissingStamp(body.ConcurrencyStamp, out var missingResult))
            {
                return Task.FromResult(missingResult);
            }

            return ExecuteAsync(async (svc, actorId, correlationId) =>
            {
                var req = new StatusActionRequest(
                    Reason: body.Reason ?? string.Empty,
                    ConcurrencyStamp: body.ConcurrencyStamp!.Value);

                var res = await svc.SuspendAsync(tenantId, req, actorId, correlationId, cancellationToken);
                return Ok(new ApiResponse<AdminOperationResult>
                {
                    Success = true,
                    Message = "Assinatura suspensa com sucesso.",
                    Data = res
                });
            });
        }

        [HttpPost("{tenantId}/subscription/reactivate")]
        [ServiceFilter(typeof(IdempotencyActionFilter))]
        public Task<IActionResult> Reactivate(
            string tenantId,
            [FromBody] StatusActionHttpRequest body,
            CancellationToken cancellationToken = default)
        {
            if (MissingStamp(body.ConcurrencyStamp, out var missingResult))
            {
                return Task.FromResult(missingResult);
            }

            return ExecuteAsync(async (svc, actorId, correlationId) =>
            {
                var req = new StatusActionRequest(
                    Reason: body.Reason ?? string.Empty,
                    ConcurrencyStamp: body.ConcurrencyStamp!.Value,
                    NewEndDate: body.NewEndDate);

                var res = await svc.ReactivateAsync(tenantId, req, actorId, correlationId, cancellationToken);
                return Ok(new ApiResponse<AdminOperationResult>
                {
                    Success = true,
                    Message = "Assinatura reativada com sucesso.",
                    Data = res
                });
            });
        }

        [HttpPost("{tenantId}/subscription/cancel")]
        [ServiceFilter(typeof(IdempotencyActionFilter))]
        public Task<IActionResult> Cancel(
            string tenantId,
            [FromBody] StatusActionHttpRequest body,
            CancellationToken cancellationToken = default)
        {
            if (MissingStamp(body.ConcurrencyStamp, out var missingResult))
            {
                return Task.FromResult(missingResult);
            }

            return ExecuteAsync(async (svc, actorId, correlationId) =>
            {
                var req = new StatusActionRequest(
                    Reason: body.Reason ?? string.Empty,
                    ConcurrencyStamp: body.ConcurrencyStamp!.Value);

                var res = await svc.CancelAsync(tenantId, req, actorId, correlationId, cancellationToken);
                return Ok(new ApiResponse<AdminOperationResult>
                {
                    Success = true,
                    Message = "Assinatura cancelada com sucesso.",
                    Data = res
                });
            });
        }

        [HttpPost("{tenantId}/subscription/extend")]
        [ServiceFilter(typeof(IdempotencyActionFilter))]
        public Task<IActionResult> Extend(
            string tenantId,
            [FromBody] ExtendHttpRequest body,
            CancellationToken cancellationToken = default)
        {
            if (MissingStamp(body.ConcurrencyStamp, out var missingResult))
            {
                return Task.FromResult(missingResult);
            }

            return ExecuteAsync(async (svc, actorId, correlationId) =>
            {
                var req = new ExtendRequest(
                    NewEndDate: body.NewEndDate,
                    Reason: body.Reason ?? string.Empty,
                    ConcurrencyStamp: body.ConcurrencyStamp!.Value);

                var res = await svc.ExtendAsync(tenantId, req, actorId, correlationId, cancellationToken);
                return Ok(new ApiResponse<AdminOperationResult>
                {
                    Success = true,
                    Message = "Vigência estendida com sucesso.",
                    Data = res
                });
            });
        }

        private static bool MissingStamp(Guid? stamp, out IActionResult result)
        {
            if (!stamp.HasValue || stamp.Value == Guid.Empty)
            {
                result = new BadRequestObjectResult(new ApiResponse<object>
                {
                    Success = false,
                    Message = "O campo concurrencyStamp é obrigatório.",
                    ErrorCode = "MISSING_CONCURRENCY_STAMP"
                });
                return true;
            }

            result = null!;
            return false;
        }

        private async Task<IActionResult> ExecuteAsync(
            Func<IAdminSubscriptionService, string, string, Task<IActionResult>> action)
        {
            if (_subscriptionService is null)
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Serviço de assinaturas administrativas não configurado."
                });
            }

            var actorUserId = User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            var correlationId = HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N");

            try
            {
                return await action(_subscriptionService, actorUserId, correlationId);
            }
            catch (AdminOperationException ex)
            {
                return StatusCode(ex.StatusCode, new ApiResponse<object>
                {
                    Success = false,
                    Message = ex.Message,
                    ErrorCode = ex.ErrorCode,
                    Data = ex.Details!
                });
            }
        }
    }
}
