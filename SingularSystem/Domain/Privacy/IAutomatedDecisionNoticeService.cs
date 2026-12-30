using System.Threading;
using System.Threading.Tasks;
using System;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Services.Antifraud;

namespace SingularSystem.Domain.Privacy
{
    public interface IAutomatedDecisionNoticeService
    {
        Task<bool> NotifyBlockedPurchaseBuyerAsync(
            CheckoutEvent checkoutEvent,
            PurchaseBlockDecision decision,
            Guid auditEventId,
            CancellationToken cancellationToken = default);
    }
}
