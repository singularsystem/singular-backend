using System;
using System.Threading;
using System.Threading.Tasks;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    /// <summary>
    /// Exceção que indica falha não-transitória no processamento de checkout
    /// (ex.: produto sem mapeamento, e-mail malformado, violação de integridade não-UNIQUE — Req 9.3).
    /// Não deve disparar retries.
    /// </summary>
    public sealed class CheckoutNonTransientException : Exception
    {
        public string FailureCode { get; }

        public CheckoutNonTransientException(string failureCode, string message, Exception? innerException = null)
            : base(message, innerException)
        {
            FailureCode = failureCode;
        }
    }

    public sealed record ProvisioningTransactionResult(
        string UserId,
        string TenantId,
        bool IsNewUser,
        bool WasReactivated,
        string PlanName,
        DateTime ActivatedAtUtc,
        int QuotaDocuments,
        int MaxUsers,
        string BuyerEmail,
        string? BuyerName,
        bool IsSamePlanContinuation = false);

    public sealed record SubscriptionTransitionResult(
        bool SubscriptionMatched,
        string? TenantId,
        string? RecipientEmail,
        string? RecipientName,
        string? PlanName,
        string? Reason,
        bool StateChanged = false);

    public interface IProvisioningService
    {
        /// <summary>
        /// Executa Fluxo 1 (compra nova) ou Fluxo 2 (upgrade/reativação) DENTRO da transação já aberta pelo job (Req 4.1–4.10).
        /// Nunca gera token nem envia e-mail aqui (pós-commit apenas).
        /// </summary>
        Task<ProvisioningTransactionResult> ProvisionApprovedOrderInTransactionAsync(
            CheckoutEvent checkoutEvent,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Sobrecarga que aceita o resultado da consulta prévia de usuário existente (resolvida uma única vez pelo job
        /// para decidir Fluxo 1 vs Fluxo 2 antes de avaliar o bloqueio de recompra).
        /// </summary>
        Task<ProvisioningTransactionResult> ProvisionApprovedOrderInTransactionAsync(
            CheckoutEvent checkoutEvent,
            ApplicationUser? preResolvedExistingUser,
            bool userAlreadyResolved,
            CancellationToken cancellationToken = default)
            => ProvisionApprovedOrderInTransactionAsync(checkoutEvent, cancellationToken);

        /// <summary>
        /// Provisiona uma compra previamente bloqueada após liberação do Admin (Req 9.8, 9.10):
        /// mesmo corpo de Fluxo 1/Fluxo 2 e <c>FirstActivatedAt</c>, SEM inserir <c>ProcessedCheckoutEvent</c>
        /// e SEM chamar <c>PurchaseBlockService</c>. Ações pós-commit (e-mail de primeiro acesso) são
        /// disparadas via <see cref="ExecutePostCommitActionsAsync"/> após o commit da transação.
        /// </summary>
        Task<ProvisioningTransactionResult> ProvisionBlockedPurchaseInTransactionAsync(
            CheckoutEvent checkoutEvent,
            CancellationToken cancellationToken = default)
            => ProvisionApprovedOrderInTransactionAsync(checkoutEvent, cancellationToken);

        /// <summary>
        /// Ações pós-commit do Fluxo 1/2: geração do token de primeiro acesso e enfileiramento de e-mail (Req 4.2, 5.1, 5.2, 6.6).
        /// </summary>
        Task ExecutePostCommitActionsAsync(
            CheckoutEvent checkoutEvent,
            Guid auditEventId,
            ProvisioningTransactionResult result,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Reenvio de token de primeiro acesso para conta já provisionada, sem reexecutar Fluxo 1 (Req 5.5, 5.8).
        /// </summary>
        Task<(bool Found, string? Error)> ResendFirstAccessAsync(
            string userEmailOrId,
            CancellationToken cancellationToken = default);
    }

    public interface ISubscriptionTransitionService
    {
        /// <summary>
        /// Transiciona Active/PastDue -> Suspended em estorno, chargeback ou cancelamento,
        /// preservando integralmente todos os dados do tenant (Req 6.1–6.4).
        /// </summary>
        Task<SubscriptionTransitionResult> SuspendSubscriptionInTransactionAsync(
            CheckoutEvent checkoutEvent,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Recalcula EndDate = StartDate + período do plano e transiciona PastDue -> Active (Req 1.3).
        /// </summary>
        Task<SubscriptionTransitionResult> RenewSubscriptionInTransactionAsync(
            CheckoutEvent checkoutEvent,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Marca assinatura como PastDue quando o gateway sinaliza atraso (subscription_late).
        /// </summary>
        Task<SubscriptionTransitionResult> MarkPastDueInTransactionAsync(
            CheckoutEvent checkoutEvent,
            CancellationToken cancellationToken = default);
    }
}
