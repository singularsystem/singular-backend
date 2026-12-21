using System;
using System.Linq;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 7.5: Property 12 — ExternalPaymentId segue a regra de precedência somente para eventos da Greenn.
    /// Validates: Requirements 6.9, 6.12, 6.13, 6.15, 6.16, 6.17, 6.18
    /// </summary>
    public sealed class ExternalPaymentIdPrecedencePropertyTests
    {
        // Feature: migracao-gateway-greenn, Property 12: ExternalPaymentId segue a regra de precedência somente para eventos da Greenn
        // Validates: Requirements 6.9, 6.12, 6.13, 6.16, 6.17
        [Property(MaxTest = 100)]
        public Property ExternalPaymentId_precedence_applies_only_to_Greenn(
            bool isGreenn,
            bool hasSubId,
            bool hasOrderId,
            PositiveInt seed)
        {
            var gateway = isGreenn ? "Greenn" : "Kiwify";
            var subId = hasSubId ? $"contract-{seed.Get}" : null;
            var orderId = hasOrderId ? $"sale-{seed.Get + 1000}" : string.Empty;

            var ev = new CheckoutEvent
            {
                Gateway = gateway,
                ExternalOrderId = orderId,
                ExternalSubscriptionId = subId,
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = $"user-{seed.Get}@example.com",
                ProductId = "prod-std"
            };

            var resolved = ProvisioningService.ResolveExternalPaymentId(ev);

            if (isGreenn)
            {
                if (hasSubId)
                {
                    return (resolved == subId).ToProperty()
                        .Label("Greenn with ExternalSubscriptionId must use ExternalSubscriptionId.");
                }

                if (hasOrderId)
                {
                    return (resolved == orderId).ToProperty()
                        .Label("Greenn without ExternalSubscriptionId must fall back to ExternalOrderId.");
                }

                return (resolved is null).ToProperty()
                    .Label("Greenn with neither identifier must resolve to null (do not provision).");
            }

            // Kiwify mantém sempre ExternalOrderId
            return (resolved == orderId).ToProperty()
                .Label("Kiwify must always keep ExternalOrderId regardless of ExternalSubscriptionId.");
        }

        [Fact]
        public async Task Kiwify_event_persists_ExternalOrderId_even_when_ExternalSubscriptionId_is_present()
        {
            using var harness = new CheckoutTestHarness();

            var ev = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "kiw-ord-9001",
                ExternalSubscriptionId = "kiw-sub-8001",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = "kiwify.buyer@example.com",
                BuyerName = "Buyer Kiwify",
                ProductId = "kiwify-plan-standard"
            };

            var res = await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(ev);
            await harness.Db.SaveChangesAsync();

            var sub = harness.Db.PlanSubscriptions.Single(s => s.TenantId == res.TenantId);
            Assert.Equal("kiw-ord-9001", sub.ExternalPaymentId);
        }

        [Fact]
        public async Task Greenn_subscription_event_persists_contract_id_in_ExternalPaymentId()
        {
            using var harness = new CheckoutTestHarness();
            harness.Db.CheckoutProductPlanMaps.Add(new CheckoutProductPlanMap
            {
                Id = Guid.NewGuid(),
                Gateway = "Greenn",
                ProductId = "Pw0iIh",
                PlanType = PlanType.Standard,
                QuotaDocuments = 5,
                DefaultMaxUsers = 0,
                Role = "AutonomousProfessional,Teacher",
                PeriodMonths = 1
            });
            await harness.Db.SaveChangesAsync();

            var ev = new CheckoutEvent
            {
                Gateway = "Greenn",
                ExternalOrderId = "10900019",
                ExternalSubscriptionId = "613756",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = "greenn.sub@example.com",
                BuyerName = "Buyer Greenn",
                ProductId = "Pw0iIh"
            };

            var res = await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(ev);
            await harness.Db.SaveChangesAsync();

            var sub = harness.Db.PlanSubscriptions.Single(s => s.TenantId == res.TenantId);
            Assert.Equal("613756", sub.ExternalPaymentId);
        }

        [Fact]
        public async Task Greenn_event_without_contract_or_sale_id_does_not_create_tenant_user_or_subscription()
        {
            using var harness = new CheckoutTestHarness();
            harness.Db.CheckoutProductPlanMaps.Add(new CheckoutProductPlanMap
            {
                Id = Guid.NewGuid(),
                Gateway = "Greenn",
                ProductId = "Pw0iIh",
                PlanType = PlanType.Standard,
                QuotaDocuments = 5,
                DefaultMaxUsers = 0,
                Role = "AutonomousProfessional,Teacher",
                PeriodMonths = 1
            });
            await harness.Db.SaveChangesAsync();

            var ev = new CheckoutEvent
            {
                Gateway = "Greenn",
                ExternalOrderId = string.Empty,
                ExternalSubscriptionId = null,
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = "no.id@example.com",
                BuyerName = "Sem Identificador",
                ProductId = "Pw0iIh"
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(ev));

            Assert.Empty(harness.Db.Users);
            Assert.Empty(harness.Db.PlanSubscriptions);
            // Garante que o log de erro não vazou PII (nem o e-mail nem o nome)
            Assert.DoesNotContain(harness.ProvisioningLogger.Messages, msg =>
                msg.Contains("no.id@example.com", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Sem Identificador", StringComparison.OrdinalIgnoreCase));
        }
    }
}
