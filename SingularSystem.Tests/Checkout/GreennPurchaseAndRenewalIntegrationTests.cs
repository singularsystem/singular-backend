using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 9.1: Testes de integração de compra (Pix e cartão) e renovação da Greenn com as fixtures reais da Fase 0.
    /// Validates: Requirements 4.15, 4.17, 4.18, 6.11, 13.7
    /// </summary>
    public sealed class GreennPurchaseAndRenewalIntegrationTests
    {
        private static async Task SeedGreennStandardProductAsync(CheckoutTestHarness harness, string offerHash = "Pw0iIh")
        {
            harness.Db.CheckoutProductPlanMaps.Add(new CheckoutProductPlanMap
            {
                Id = Guid.NewGuid(),
                Gateway = "Greenn",
                ProductId = offerHash,
                PlanType = PlanType.Standard,
                QuotaDocuments = 5,
                DefaultMaxUsers = 0,
                Role = "AutonomousProfessional,Teacher",
                PeriodMonths = 1
            });
            await harness.Db.SaveChangesAsync();
        }

        private static async Task DispatchGreennFixtureAsync(CheckoutTestHarness harness, byte[] rawBody, string jobSuffix)
        {
            var parsed = harness.GreennAdapter.Parse(rawBody);
            var key = harness.GreennAdapter.ExtractIdempotencyKey(parsed);
            var audit = await harness.AuditTrail.RecordReceptionAsync(
                gateway: GreennGatewayAdapter.CanonicalGatewayName,
                externalOrderId: string.IsNullOrWhiteSpace(key.ExternalOrderId) ? $"req-{jobSuffix}" : key.ExternalOrderId,
                eventType: key.EventType,
                sourceIp: null,
                result: parsed.EventType == CheckoutEventType.Unknown
                    ? CheckoutAuditEvent.ResultNaoMapeado
                    : CheckoutAuditEvent.ResultAceito,
                rawPayload: rawBody);

            await harness.ProcessJob.ExecuteAsync(audit.Id, $"job-{jobSuffix}");
        }

        [Fact]
        public async Task Pix_full_sequence_pix01_to_pix04_creates_single_tenant_user_and_subscription()
        {
            using var harness = new CheckoutTestHarness();
            await SeedGreennStandardProductAsync(harness);

            await DispatchGreennFixtureAsync(harness, GreennFixtures.LoadBytes(GreennFixtures.Pix01ContractCreatedPending), "pix-01");
            await DispatchGreennFixtureAsync(harness, GreennFixtures.LoadBytes(GreennFixtures.Pix02SaleWaitingPayment), "pix-02");
            await DispatchGreennFixtureAsync(harness, GreennFixtures.LoadBytes(GreennFixtures.Pix03SalePaid), "pix-03");
            await DispatchGreennFixtureAsync(harness, GreennFixtures.LoadBytes(GreennFixtures.Pix04ContractPaid), "pix-04");

            var user = Assert.Single(harness.Db.Users);
            Assert.Equal("teste.fixture@example.com", user.Email);
            var sub = Assert.Single(harness.Db.PlanSubscriptions);
            Assert.Equal(user.Id, sub.TenantId);
            Assert.Equal(SubscriptionStatus.Active, sub.Status);
            Assert.Equal("613756", sub.ExternalPaymentId);
            var welcome = Assert.Single(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Welcome);
            Assert.Equal("Greenn", welcome.Gateway);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Card_purchase_pair_in_either_order_creates_single_tenant_user_and_subscription(bool saleFirst)
        {
            using var harness = new CheckoutTestHarness();
            await SeedGreennStandardProductAsync(harness);

            var saleBytes = GreennFixtures.LoadBytes(GreennFixtures.CardCancel01SalePaid);
            var contractBytes = GreennFixtures.LoadBytes(GreennFixtures.CardCancel02ContractPaid);

            if (saleFirst)
            {
                await DispatchGreennFixtureAsync(harness, saleBytes, "card-sale");
                await DispatchGreennFixtureAsync(harness, contractBytes, "card-contract");
            }
            else
            {
                await DispatchGreennFixtureAsync(harness, contractBytes, "card-contract");
                await DispatchGreennFixtureAsync(harness, saleBytes, "card-sale");
            }

            var user = Assert.Single(harness.Db.Users);
            var sub = Assert.Single(harness.Db.PlanSubscriptions);
            Assert.Equal(user.Id, sub.TenantId);
            Assert.Equal(SubscriptionStatus.Active, sub.Status);
            Assert.Equal("613905", sub.ExternalPaymentId);
            Assert.Single(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Welcome);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Two_contract_paid_events_purchase_and_derived_renewal_keep_single_account_and_later_refund_suspends_same_subscription(
            bool initialFirst)
        {
            using var harness = new CheckoutTestHarness();
            await SeedGreennStandardProductAsync(harness);

            // Compra inicial (fixture real card-cancel-02-contract-paid)
            var initialBytes = GreennFixtures.LoadBytes(GreennFixtures.CardCancel02ContractPaid);

            // Renovação: sem Payload_Real (evidência E10), payload DERIVADO de card-cancel-02-contract-paid
            // com currentSale.id novo (10999999) e mesmo contract.id (613905) e mesmo e-mail.
            var renewalNode = JsonNode.Parse(GreennFixtures.LoadText(GreennFixtures.CardCancel02ContractPaid))!.AsObject();
            renewalNode["currentSale"]!["id"] = 10999999;
            renewalNode["oldStatus"] = "paid";
            var renewalBytes = Encoding.UTF8.GetBytes(renewalNode.ToJsonString());

            if (initialFirst)
            {
                await DispatchGreennFixtureAsync(harness, initialBytes, "initial");
                await DispatchGreennFixtureAsync(harness, renewalBytes, "renewal-derived");
            }
            else
            {
                await DispatchGreennFixtureAsync(harness, renewalBytes, "renewal-derived");
                await DispatchGreennFixtureAsync(harness, initialBytes, "initial");
            }

            var user = Assert.Single(harness.Db.Users);
            var sub = Assert.Single(harness.Db.PlanSubscriptions);
            Assert.Equal(user.Id, sub.TenantId);
            Assert.Equal(SubscriptionStatus.Active, sub.Status);
            Assert.Equal("613905", sub.ExternalPaymentId);

            // Reembolso posterior com sale.id da renovação (10999999) e client_has_contract_id = 613905
            // suspende a MESMA assinatura (Req 6.11).
            var refundNode = JsonNode.Parse(GreennFixtures.LoadText(GreennFixtures.CardCancel04SaleRefunded))!.AsObject();
            refundNode["sale"]!["id"] = 10999999;
            var refundBytes = Encoding.UTF8.GetBytes(refundNode.ToJsonString());

            await DispatchGreennFixtureAsync(harness, refundBytes, "refund-after-renewal");

            var reloadedSub = Assert.Single(harness.Db.PlanSubscriptions);
            Assert.Equal(sub.ID, reloadedSub.ID);
            Assert.Equal(SubscriptionStatus.Suspended, reloadedSub.Status);
            Assert.Single(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Suspension);
        }
    }
}
