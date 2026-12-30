using System;
using System.Threading;
using System.Threading.Tasks;
using SingularSystem.Integrations.Checkout;

namespace SingularSystem.Jobs
{
    /// <summary>
    /// Identificadores determinísticos e nomes de fila Hangfire para o módulo de Checkout (Req 1.9, 7.1–7.7).
    /// </summary>
    public static class CheckoutJobIds
    {
        public const string CheckoutQueue = "checkout";
        public const string CheckoutEmailQueue = "checkout-email";
        public const string CheckoutRetentionQueue = "checkout-retention";
        public const string ReconcileRecurringJobId = "checkout-reconcile";
        public const string RetentionCleanupRecurringJobId = "checkout-retention-cleanup";

        public static string ForEvent(string gateway, string externalOrderId, string eventType) =>
            $"checkout-{SanitizeSegment(gateway)}-{SanitizeSegment(externalOrderId)}-{SanitizeSegment(eventType)}";

        public static string ForEmail(string gateway, string externalOrderId, string emailType) =>
            $"checkout-email-{SanitizeSegment(gateway)}-{SanitizeSegment(externalOrderId)}-{SanitizeSegment(emailType)}";

        private static string SanitizeSegment(string value) =>
            string.IsNullOrWhiteSpace(value) ? "unknown" : value.Trim();
    }

    public enum CheckoutEmailType
    {
        Welcome = 1,
        UpgradeConfirmation = 2,
        Suspension = 3,
        Reactivation = 4,
        ResendFirstAccess = 5,
        PasswordReset = 6,
        BlockedPurchaseSupportAlert = 7,
        BlockedPurchaseBuyerNotice = 8
    }

    public sealed record CheckoutEmailDispatchRequest(
        string Gateway,
        string ExternalOrderId,
        CheckoutEmailType EmailType,
        string RecipientEmail,
        string? RecipientName,
        string? PlanName = null,
        DateTime? ActivatedAtUtc = null,
        int? QuotaDocuments = null,
        int? MaxUsers = null,
        string? FirstAccessToken = null,
        string? SuspensionReason = null,
        Guid? AuditEventId = null,
        string? ResendNonce = null);

    /// <summary>
    /// Contrato de execução do job de Fase 2 (provisionamento/transição transacional).
    /// </summary>
    public interface IProcessCheckoutEventJob
    {
        Task ExecuteAsync(Guid auditEventId, string deterministicJobId, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Contrato de execução do job de disparo de e-mails transacionais de checkout.
    /// </summary>
    public interface ISendTransactionalEmailJob
    {
        Task ExecuteAsync(CheckoutEmailDispatchRequest request, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Contrato de alerta interno para falhas terminantes de provisionamento (Req 9.5).
    /// </summary>
    public interface ICheckoutInternalAlertJob
    {
        Task ExecuteAsync(string externalOrderId, Guid auditEventId, string sanitizedReason, int totalAttempts, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Abstração de agendamento de jobs Hangfire do Módulo 4, com deduplicação determinística por chave de evento.
    /// </summary>
    public interface ICheckoutJobScheduler
    {
        /// <summary>
        /// Enfileira o processamento assíncrono na fila <c>"checkout"</c> com dedup determinística.
        /// Retorna o job id efetivo (ou o determinístico se já enfileirado).
        /// </summary>
        string EnqueueProcessEvent(Guid auditEventId, CheckoutIdempotencyKey key);

        /// <summary>
        /// Enfileira o envio de e-mail transacional na fila <c>"checkout-email"</c> com dedup por <c>(Gateway, ExternalOrderId, EmailType)</c>.
        /// </summary>
        string EnqueueEmail(CheckoutEmailDispatchRequest request);

        /// <summary>
        /// Enfileira alerta interno para a equipe responsável em caso de falha terminante de provisionamento (Req 9.5).
        /// </summary>
        string EnqueueInternalAlert(string externalOrderId, Guid auditEventId, string sanitizedReason, int totalAttempts);

        /// <summary>
        /// Enfileira o reprocessamento de uma Compra_Bloqueada na fila <c>"checkout"</c> após falha na liberação pelo Admin (Req 9.10).
        /// </summary>
        string EnqueueReprocessBlockedPurchase(Guid blockedPurchaseId, string? adminUserId)
            => $"reprocess-blocked-{blockedPurchaseId:N}";
    }
}
