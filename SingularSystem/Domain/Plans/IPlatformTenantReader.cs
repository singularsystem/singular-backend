using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Plans.Enums;

namespace SingularSystem.Domain.Plans
{
    public sealed record TenantListItem(
        string TenantId,
        string? OwnerName,
        string? OwnerEmail,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] PlanType PlanType,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] SubscriptionStatus Status,
        int QuotaDocuments,
        int UsedStudents,
        int MaxUsers,
        int UserCount,
        DateTime StartDate,
        DateTime? EndDate,
        DateTime SubscriptionCreatedAt,
        Guid ConcurrencyStamp,
        string? ExternalPaymentId = null);

    public sealed record TenantDetail(
        TenantListItem Current,
        IReadOnlyList<PlanSubscriptionHistoryItem> History,
        ProfessionalConfigDto ProfessionalConfig,
        IReadOnlyList<TenantUserSummary> Users,
        IReadOnlyList<AdminAuditEventDto> RecentAuditEvents);

    public sealed record PlanSubscriptionHistoryItem(
        Guid Id,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] PlanType PlanType,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] SubscriptionStatus Status,
        int QuotaDocuments,
        int MaxUsers,
        DateTime StartDate,
        DateTime? EndDate,
        DateTime CreatedAt);

    public sealed record TenantUserSummary(
        string UserId,
        string FullName,
        string Email,
        IReadOnlyList<string> Roles,
        bool IsActive,
        DateTime CreatedAt);

    public interface IPlatformTenantReader
    {
        // Modo_Plataforma: tenantId é sempre explícito, nunca lido de ITenantContext do chamador (D2).
        Task<(IReadOnlyList<TenantListItem> Items, int Total)> ListAsync(
            PlanType? plan,
            SubscriptionStatus? status,
            string? search,
            int page,
            int pageSize,
            CancellationToken cancellationToken = default);

        Task<TenantDetail?> GetDetailAsync(
            string tenantId,
            CancellationToken cancellationToken = default);
    }
}
