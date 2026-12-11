using System;
using System.Threading;
using System.Threading.Tasks;
using SingularSystem.Domain.Plans.Enums;

namespace SingularSystem.Domain.Plans
{
    public sealed record CreateTenantRequest(
        string Email,
        string BuyerName,
        PlanType PlanType,
        DateTime StartDate,
        DateTime? EndDate,
        int? QuotaDocuments,
        int? MaxUsers,
        string Reason);

    public sealed record ChangePlanRequest(
        PlanType NewPlanType,
        int? QuotaDocuments,
        int? MaxUsers,
        string Reason,
        Guid ConcurrencyStamp);

    public sealed record ChangeQuotaRequest(
        int QuotaDocuments,
        int MaxUsers,
        string Reason,
        Guid ConcurrencyStamp);

    public sealed record ExtendRequest(
        DateTime NewEndDate,
        string Reason,
        Guid ConcurrencyStamp);

    public sealed record StatusActionRequest(
        string Reason,
        Guid ConcurrencyStamp,
        DateTime? NewEndDate = null);

    public sealed record AdminOperationResult(
        TenantListItem Tenant,
        bool QuotaExceeded = false,
        int? UsedStudents = null,
        int? QuotaLimit = null,
        bool UsersExceeded = false,
        int? UserCount = null,
        int? MaxUsersLimit = null,
        bool SubordinatesRetained = false,
        int? SubordinateCount = null,
        bool FirstAccessEmailSent = true);

    public sealed class AdminOperationException : Exception
    {
        public int StatusCode { get; }
        public string ErrorCode { get; }
        public object? Details { get; }

        public AdminOperationException(
            int statusCode,
            string errorCode,
            string message,
            object? details = null,
            Exception? innerException = null)
            : base(message, innerException)
        {
            StatusCode = statusCode;
            ErrorCode = errorCode;
            Details = details;
        }
    }

    public interface IAdminSubscriptionService
    {
        Task<AdminOperationResult> CreateAsync(CreateTenantRequest request, string actorUserId, string correlationId, CancellationToken ct = default);
        Task<AdminOperationResult> ChangePlanAsync(string tenantId, ChangePlanRequest request, string actorUserId, string correlationId, CancellationToken ct = default);
        Task<AdminOperationResult> ChangeQuotaAsync(string tenantId, ChangeQuotaRequest request, string actorUserId, string correlationId, CancellationToken ct = default);
        Task<AdminOperationResult> SuspendAsync(string tenantId, StatusActionRequest request, string actorUserId, string correlationId, CancellationToken ct = default);
        Task<AdminOperationResult> ReactivateAsync(string tenantId, StatusActionRequest request, string actorUserId, string correlationId, CancellationToken ct = default);
        Task<AdminOperationResult> CancelAsync(string tenantId, StatusActionRequest request, string actorUserId, string correlationId, CancellationToken ct = default);
        Task<AdminOperationResult> ExtendAsync(string tenantId, ExtendRequest request, string actorUserId, string correlationId, CancellationToken ct = default);
    }
}
