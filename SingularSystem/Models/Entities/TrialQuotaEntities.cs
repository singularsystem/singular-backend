using System;

namespace SingularSystem.Models.Entities
{
    public enum TrialOperationType
    {
        Ia = 1,
        Pdf = 2
    }

    public enum TrialReservationState
    {
        Reserved = 1,
        Confirmed = 2,
        Released = 3,
        ExpiredNotConsumed = 4
    }

    /// <summary>
    /// Contador persistido de unidades CONFIRMADAS por Tenant e tipo de operação durante o Período_Inicial.
    /// Também atua como linha de trava (UPDATE de UpdatedAt) para serializar reservas concorrentes (Req 1.8).
    /// </summary>
    public class TrialQuotaCounter
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public TrialOperationType OperationType { get; set; }
        public int Count { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    /// <summary>
    /// Registro persistente de Chave_Contagem_PDF confirmada por Tenant durante o Período_Inicial (Req 1.8, 1.20).
    /// </summary>
    public class TrialQuotaCountedKey
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string CountingKeyHash { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
    }

    /// <summary>
    /// Reserva atômica de unidade de cota do Período_Inicial (fase 1 de 2 — Req 1.4, 1.21, 1.22, 1.23).
    /// Permite reservas-irmãs concorrentes para a mesma Chave_Contagem_PDF.
    /// </summary>
    public class TrialQuotaReservation
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public TrialOperationType OperationType { get; set; }
        public string? CountingKeyHash { get; set; }
        public TrialReservationState State { get; set; }
        public DateTime ReservedAtUtc { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
        public DateTime? ResolvedAtUtc { get; set; }
    }
}
