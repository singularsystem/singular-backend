using System;
using System.IO;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SingularSystem.Domain.Idempotency;
using SingularSystem.Models;

namespace SingularSystem.Filters
{
    public sealed class IdempotencyActionFilter : IAsyncResourceFilter, IAsyncActionFilter
    {
        public const string IdempotencyKeyHeader = "Idempotency-Key";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private readonly IIdempotencyService _idempotencyService;

        public IdempotencyActionFilter(IIdempotencyService idempotencyService)
        {
            _idempotencyService = idempotencyService ?? throw new ArgumentNullException(nameof(idempotencyService));
        }

        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            if (IsWriteMethod(context.HttpContext.Request.Method))
            {
                context.HttpContext.Request.EnableBuffering();
            }

            await next();
        }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var request = context.HttpContext.Request;
            if (!IsWriteMethod(request.Method))
            {
                await next();
                return;
            }

            if (!request.Headers.TryGetValue(IdempotencyKeyHeader, out var keyValues) ||
                string.IsNullOrWhiteSpace(keyValues.ToString()))
            {
                context.Result = new BadRequestObjectResult(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Cabeçalho Idempotency-Key é obrigatório.",
                    ErrorCode = "MISSING_IDEMPOTENCY_KEY"
                });
                return;
            }

            var key = keyValues.ToString().Trim();
            var route = $"{request.Method.ToUpperInvariant()}:{request.Path.Value?.TrimEnd('/') ?? string.Empty}";
            var actorUserId = context.HttpContext.User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous";

            var rawBody = await ReadRequestBodyAsync(request);
            var reservation = await _idempotencyService.TryReserveAsync(
                key,
                route,
                actorUserId,
                rawBody,
                context.HttpContext.RequestAborted);

            switch (reservation.Outcome)
            {
                case IdempotencyOutcome.Replay:
                    context.Result = new ContentResult
                    {
                        StatusCode = reservation.StoredStatusCode ?? StatusCodes.Status200OK,
                        ContentType = "application/json; charset=utf-8",
                        Content = reservation.StoredResponseJson ?? "{}"
                    };
                    return;

                case IdempotencyOutcome.BodyMismatch:
                    context.Result = new ObjectResult(new ApiResponse<object>
                    {
                        Success = false,
                        Message = "Idempotency-Key já utilizada com corpo diferente.",
                        ErrorCode = "IDEMPOTENCY_BODY_MISMATCH"
                    })
                    {
                        StatusCode = StatusCodes.Status422UnprocessableEntity
                    };
                    return;

                case IdempotencyOutcome.InProgress:
                    context.Result = new ConflictObjectResult(new ApiResponse<object>
                    {
                        Success = false,
                        Message = "Requisição com a mesma Idempotency-Key está em andamento.",
                        ErrorCode = "IDEMPOTENCY_IN_PROGRESS"
                    });
                    return;
            }

            ActionExecutedContext executed;
            try
            {
                executed = await next();
            }
            catch
            {
                await _idempotencyService.ReleaseAsync(key, route, actorUserId, context.HttpContext.RequestAborted);
                throw;
            }

            if (executed.Exception is not null && !executed.ExceptionHandled)
            {
                await _idempotencyService.ReleaseAsync(key, route, actorUserId, context.HttpContext.RequestAborted);
                return;
            }

            var (statusCode, responseObj, errorCode) = ExtractResultInfo(executed.Result);

            if (statusCode >= 500 || string.Equals(errorCode, "CONCURRENT_MODIFICATION", StringComparison.Ordinal))
            {
                await _idempotencyService.ReleaseAsync(key, route, actorUserId, context.HttpContext.RequestAborted);
                return;
            }

            var responseJson = responseObj is string raw
                ? raw
                : JsonSerializer.Serialize(responseObj ?? new { }, JsonOptions);

            await _idempotencyService.CompleteAsync(
                key,
                route,
                actorUserId,
                statusCode,
                responseJson,
                context.HttpContext.RequestAborted);
        }

        private static bool IsWriteMethod(string method) =>
            HttpMethods.IsPost(method) ||
            HttpMethods.IsPut(method) ||
            HttpMethods.IsPatch(method) ||
            HttpMethods.IsDelete(method);

        private static async Task<string> ReadRequestBodyAsync(HttpRequest request)
        {
            if (request.Body is null || !request.Body.CanRead)
            {
                return string.Empty;
            }

            if (request.Body.CanSeek)
            {
                request.Body.Position = 0;
            }

            using var reader = new StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var body = await reader.ReadToEndAsync();

            if (request.Body.CanSeek)
            {
                request.Body.Position = 0;
            }

            return body;
        }

        private static (int StatusCode, object? Value, string? ErrorCode) ExtractResultInfo(IActionResult? result)
        {
            if (result is ObjectResult obj)
            {
                var status = obj.StatusCode ?? StatusCodes.Status200OK;
                string? errCode = null;
                if (obj.Value is not null)
                {
                    var prop = obj.Value.GetType().GetProperty("ErrorCode");
                    errCode = prop?.GetValue(obj.Value) as string;
                }
                return (status, obj.Value, errCode);
            }

            if (result is JsonResult jr)
            {
                return (jr.StatusCode ?? StatusCodes.Status200OK, jr.Value, null);
            }

            if (result is StatusCodeResult scr)
            {
                return (scr.StatusCode, null, null);
            }

            return (StatusCodes.Status200OK, null, null);
        }
    }
}
