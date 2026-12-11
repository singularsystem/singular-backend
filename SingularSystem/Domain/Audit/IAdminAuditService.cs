using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SingularSystem.Domain.Audit
{
    public sealed record AdminAuditEventDto(
        Guid Id,
        DateTime OccurredAtUtc,
        string ActorUserId,
        string ActorEmail,
        string TenantId,
        string Action,
        string? BeforeJson,
        string? AfterJson,
        string Reason,
        string CorrelationId);

    public interface IAdminAuditService
    {
        public const string DefaultRetentionPolicy = "Indefinida — nenhuma política de expurgo aplicada nesta versão";

        /// <summary>
        /// Adiciona o evento ao DbContext escopado da requisição sem chamar SaveChangesAsync.
        /// Deve ser usado dentro da mesma transação da operação principal (Req 11.1, 11.5).
        /// </summary>
        void Append(
            string actorUserId,
            string actorEmail,
            string tenantId,
            string action,
            object? before,
            object? after,
            string reason,
            string correlationId);

        /// <summary>
        /// Adiciona e grava imediatamente o evento em commit próprio (usado pelo filtro das rotas existentes).
        /// </summary>
        Task AppendAndSaveAsync(
            string actorUserId,
            string actorEmail,
            string tenantId,
            string action,
            object? before,
            object? after,
            string? reason,
            string correlationId,
            CancellationToken ct = default);

        Task<(IReadOnlyList<AdminAuditEventDto> Items, int Total)> QueryAsync(
            string? tenantId,
            string? actorUserId,
            string? action,
            DateTime? fromUtc,
            DateTime? toUtc,
            int page,
            int pageSize,
            CancellationToken ct = default);

        Task<IReadOnlyList<AdminAuditEventDto>> GetRecentForTenantAsync(
            string tenantId,
            int take,
            CancellationToken ct = default);
    }
}
