using System;
using System.Linq;
using System.Threading.Tasks;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Compra com e-mail de usuário previamente desativado (IsActive=false) deve reativar a conta
    /// e seguir o caminho de primeiro acesso (token + e-mail de boas-vindas).
    /// </summary>
    public sealed class ProvisioningInactiveUserReactivationTests
    {
        private static CheckoutEvent NewEvent(string email, string orderId) => new()
        {
            Gateway = "Kiwify",
            ExternalOrderId = orderId,
            EventType = CheckoutEventType.OrderApproved,
            BuyerEmail = email,
            BuyerName = "Comprador Teste",
            ProductId = "kiwify-plan-standard"
        };

        [Fact]
        public async Task Purchase_with_inactive_user_reactivates_and_sends_welcome_with_first_access_token()
        {
            using var harness = new CheckoutTestHarness();
            var email = $"inativo-{Guid.NewGuid():N}@exemplo.com";

            var first = await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(NewEvent(email, "ord-a"));
            await harness.Db.SaveChangesAsync();

            var user = await harness.UserManager.FindByIdAsync(first.UserId);
            Assert.NotNull(user);
            user!.IsActive = false;
            await harness.UserManager.UpdateAsync(user);
            harness.Scheduler.EnqueuedEmails.Clear();

            var ev = NewEvent(email, "ord-b");
            var result = await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(ev);
            await harness.Db.SaveChangesAsync();
            await harness.ProvisioningService.ExecutePostCommitActionsAsync(ev, Guid.NewGuid(), result);

            Assert.Equal(first.UserId, result.UserId);
            Assert.True(result.IsNewUser);

            var reloaded = await harness.UserManager.FindByIdAsync(first.UserId);
            Assert.True(reloaded!.IsActive);
            Assert.True(reloaded.MustChangePassword);

            var mail = Assert.Single(harness.Scheduler.EnqueuedEmails);
            Assert.Equal(CheckoutEmailType.Welcome, mail.EmailType);
            Assert.False(string.IsNullOrWhiteSpace(mail.FirstAccessToken));
        }

        [Fact]
        public async Task Purchase_with_active_user_still_follows_upgrade_flow()
        {
            using var harness = new CheckoutTestHarness();
            var email = $"ativo-{Guid.NewGuid():N}@exemplo.com";

            await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(NewEvent(email, "ord-a"));
            await harness.Db.SaveChangesAsync();
            harness.Scheduler.EnqueuedEmails.Clear();

            var ev = NewEvent(email, "ord-b");
            var result = await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(ev);
            await harness.Db.SaveChangesAsync();
            await harness.ProvisioningService.ExecutePostCommitActionsAsync(ev, Guid.NewGuid(), result);

            Assert.False(result.IsNewUser);
            Assert.DoesNotContain(harness.Scheduler.EnqueuedEmails, m => m.EmailType == CheckoutEmailType.Welcome);
        }
    }
}
