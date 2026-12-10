using System;

namespace SingularSystem.Models.Entities
{
    public enum RefundOrigin
    {
        Reembolso = 1,
        Chargeback = 2
    }

    /// <summary>
    /// Histórico estruturado de reembolso ou chargeback (Req 4, 8, 13).
    /// Jamais armazena CPF em texto claro nem SourceIp.
    /// </summary>
    public class RefundRecord
    {
        public Guid Id { get; set; }
        public string ExternalOrderId { get; set; } = string.Empty;
        public string? TenantId { get; set; }
        public string? HashCpf { get; set; }
        public string? EmailDomain { get; set; }
        public RefundOrigin Origin { get; set; }
        public DateTime OccurredAtUtc { get; set; }
    }

    public enum RefundAlertKeyType
    {
        Cpf = 1,
        Domain = 2
    }

    /// <summary>
    /// Alerta de reembolso em série acumulado por CPF (Hash_CPF) ou domínio não comum (Req 5, 6, 13).
    /// </summary>
    public class RefundSeriesAlert
    {
        public Guid Id { get; set; }
        public RefundAlertKeyType KeyType { get; set; }
        public string KeyValue { get; set; } = string.Empty;
        public int RefundCount { get; set; }
        public string ExternalOrderIdsJson { get; set; } = "[]";
        public DateTime FirstRefundAtUtc { get; set; }
        public DateTime LastRefundAtUtc { get; set; }
    }

    /// <summary>
    /// Evento de compra nova negado pelo Bloqueio_Recompra (Req 8, 9, 11, 13, 14).
    /// </summary>
    public class BlockedPurchase
    {
        public Guid Id { get; set; }
        public string ExternalOrderId { get; set; } = string.Empty;
        public string? HashCpf { get; set; }
        public Guid? MatchedRefundRecordId { get; set; }
        public DateTime BlockedAtUtc { get; set; }
        public DateTime? RefundedAtUtc { get; set; }
        public string? ReleasedOrRefundedBy { get; set; }
        public bool SupportAlertSent { get; set; }

        // Reprocessamento após liberação pelo Admin (Req 9.8–9.10)
        public Guid? CheckoutAuditEventId { get; set; }
        public DateTime? ProvisionedAtUtc { get; set; }
        public string? ProvisionedTenantId { get; set; }
        public string? ProvisionedByAdminUserId { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        public byte[]? RowVersion { get; set; }
    }

    /// <summary>
    /// Liberação imutável concedida por Admin para um Hash_CPF (Req 8.16, 9, 13).
    /// Cobre somente RefundRecord com OccurredAtUtc &lt;= GrantedAtUtc.
    /// </summary>
    public class BlockReleaseGrant
    {
        public Guid Id { get; set; }
        public string HashCpf { get; set; } = string.Empty;
        public string ExternalOrderId { get; set; } = string.Empty;
        public string AdminUserId { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public DateTime GrantedAtUtc { get; set; }
    }
}
