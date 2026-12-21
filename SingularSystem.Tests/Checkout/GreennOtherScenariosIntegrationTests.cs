using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 9.4: Testes de integração dos demais cenários da Greenn:
    /// pagamento único (TRANSACTION), evento sem IDs, evento órfão, sequência real <c>card-cancel-01</c> a <c>04</c>,
    /// chargeback derivado e <c>SubscriptionLate</c> (<c>unpaid</c>).
    /// Validates: Requirements 6.2, 6.5, 6.7, 6.14, 6.15, 6.18, 6.21, 13.7
    /// </summary>
    public sealed class GreennOtherScenariosIntegrationTests
    {
        private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
        {
            public StaticOptionsMonitor(T value) => CurrentValue = value;
            public T CurrentValue { get; }
            public T Get(string? name) => CurrentValue;
            public IDisposable? OnChange(Action<T, string?> listener) => null;
        }

        private static async Task SeedGreennProductAsync(CheckoutTestHarness harness, string productId = "Pw0iIh")
        {
            harness.Db.CheckoutProductPlanMaps.Add(new CheckoutProductPlanMap
            {
                Id = Guid.NewGuid(),
                Gateway = "Greenn",
                ProductId = productId,
                PlanType = PlanType.Standard,
                QuotaDocuments = 5,
                DefaultMaxUsers = 0,
                Role = "AutonomousProfessional,Teacher",
                PeriodMonths = 1
            });
            await harness.Db.SaveChangesAsync();
        }

        private static async Task<IActionResult> PostGreennWebhookAsync(CheckoutTestHarness harness, byte[] rawBody)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = HttpMethods.Post;
            ctx.Request.Scheme = "https";
            ctx.Request.ContentType = "application/json";
            ctx.Request.Body = new MemoryStream(rawBody);
            ctx.Request.ContentLength = rawBody.Length;
            ctx.Request.Headers[GreennGatewayAdapter.WebhookTokenHeader] = harness.Options.Greenn.WebhookToken;
            harness.WebhookController.ControllerContext = new ControllerContext { HttpContext = ctx };
            return await harness.WebhookController.WebhookGreenn(CancellationToken.None);
        }

        [Fact]
        public async Task Single_payment_without_contract_id_saves_sale_id_and_subsequent_refund_suspends_it()
        {
            using var harness = new CheckoutTestHarness();
            await SeedGreennProductAsync(harness, "OfferTx1");

            var buyPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = "sale",
                @event = "saleUpdated",
                oldStatus = "waiting_payment",
                currentStatus = "paid",
                sale = new { id = 88001122, status = "paid", type = "TRANSACTION" },
                product = new { id = 213761, type = "TRANSACTION" },
                offer = new { hash = "OfferTx1" },
                client = new { email = "tx.buyer@example.com", name = "Compra Unica", cpf_cnpj = "529.982.247-25" }
            }));

            Assert.IsType<OkObjectResult>(await PostGreennWebhookAsync(harness, buyPayload));
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            var sub = Assert.Single(harness.Db.PlanSubscriptions);
            Assert.Equal("88001122", sub.ExternalPaymentId);
            Assert.Equal(SubscriptionStatus.Active, sub.Status);

            var refundPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = "sale",
                @event = "saleUpdated",
                oldStatus = "refunded",
                currentStatus = "refunded",
                sale = new { id = 88001122, status = "refunded", type = "TRANSACTION" },
                product = new { id = 213761, type = "TRANSACTION" },
                offer = new { hash = "OfferTx1" },
                client = new { email = "tx.buyer@example.com", name = "Compra Unica", cpf_cnpj = "529.982.247-25" }
            }));

            Assert.IsType<OkObjectResult>(await PostGreennWebhookAsync(harness, refundPayload));
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            var reloaded = Assert.Single(harness.Db.PlanSubscriptions);
            Assert.Equal(sub.ID, reloaded.ID);
            Assert.Equal(SubscriptionStatus.Suspended, reloaded.Status);
            Assert.Single(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Suspension);
        }

        [Fact]
        public async Task Event_without_contract_id_sale_id_or_currentSale_id_returns_200_nao_mapeado_and_creates_nothing()
        {
            using var harness = new CheckoutTestHarness();
            await SeedGreennProductAsync(harness);

            var noIdPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = "contract",
                @event = "contractUpdated",
                oldStatus = "created",
                currentStatus = "paid",
                product = new { id = 213761, type = "SUBSCRIPTION" },
                offer = new { hash = "Pw0iIh" },
                client = new { email = "noid@example.com", name = "Sem Id" }
            }));

            Assert.IsType<OkObjectResult>(await PostGreennWebhookAsync(harness, noIdPayload));
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            Assert.Empty(harness.Db.Users);
            Assert.Empty(harness.Db.PlanSubscriptions);
            Assert.Empty(harness.Scheduler.EnqueuedEvents);
            var audit = Assert.Single(harness.Db.CheckoutAuditEvents);
            Assert.Equal(CheckoutAuditEvent.ResultNaoMapeado, audit.Result);
        }

        [Fact]
        public async Task Orphan_refund_cancel_and_chargeback_return_200_record_audit_and_have_no_effect()
        {
            using var harness = new CheckoutTestHarness();

            Assert.IsType<OkObjectResult>(await PostGreennWebhookAsync(harness, GreennFixtures.LoadBytes(GreennFixtures.CardRefund01SaleRefunded)));
            Assert.IsType<OkObjectResult>(await PostGreennWebhookAsync(harness, GreennFixtures.LoadBytes(GreennFixtures.CardRefund02ContractCanceled)));

            // Chargeback derivado da fixture de reembolso (evidência E10: sem Payload_Real de chargeback)
            var cbNode = JsonNode.Parse(GreennFixtures.LoadText(GreennFixtures.CardRefund01SaleRefunded))!.AsObject();
            cbNode["currentStatus"] = "chargedback";
            cbNode["sale"]!["status"] = "chargedback";
            cbNode["sale"]!["id"] = 10990001;
            Assert.IsType<OkObjectResult>(await PostGreennWebhookAsync(harness, Encoding.UTF8.GetBytes(cbNode.ToJsonString())));

            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            Assert.Empty(harness.Db.Users);
            Assert.Empty(harness.Db.PlanSubscriptions);
            Assert.Empty(harness.Scheduler.EnqueuedEmails);
            Assert.Equal(3, harness.Db.CheckoutAuditEvents.Count());
        }

        [Fact]
        public async Task Card_cancel_real_sequence_01_to_04_keeps_active_on_cancel_and_suspends_on_later_refund()
        {
            var opts = new CheckoutOptions
            {
                HashCpfSecret = string.Empty,
                Kiwify = new KiwifyCheckoutOptions { WebhookToken = CheckoutTestHarness.DefaultSecret },
                Greenn = new GreennCheckoutOptions { WebhookToken = CheckoutTestHarness.DefaultGreennSecret }
            };
            using var harness = new CheckoutTestHarness(customOptions: opts);
            await SeedGreennProductAsync(harness);

            var monitor = new StaticOptionsMonitor<CheckoutOptions>(opts);
            var hashService = new HashCpfService(monitor);
            var refundService = new RefundRecordService(harness.Db, monitor, harness.AuditTrail);
            var alertService = new RefundSeriesAlertService(harness.Db, monitor, harness.AuditTrail);
            var job = new ProcessCheckoutEventJob(
                harness.Db,
                harness.AdapterSelector,
                harness.AuditTrail,
                harness.ProvisioningService,
                harness.TransitionService,
                harness.Scheduler,
                Options.Create(opts),
                harness.ProcessJobLogger,
                hashCpfService: hashService,
                refundRecordService: refundService,
                refundAlertService: alertService);

            async Task SendAndRunAsync(string fixture)
            {
                var before = harness.Scheduler.EnqueuedEvents.Count;
                Assert.IsType<OkObjectResult>(await PostGreennWebhookAsync(harness, GreennFixtures.LoadBytes(fixture)));
                for (var i = before; i < harness.Scheduler.EnqueuedEvents.Count; i++)
                {
                    var item = harness.Scheduler.EnqueuedEvents[i];
                    await job.ExecuteAsync(item.AuditEventId, item.JobId);
                }
            }

            // 1. Compra (card-cancel-01-sale-paid + card-cancel-02-contract-paid)
            await SendAndRunAsync(GreennFixtures.CardCancel01SalePaid);
            await SendAndRunAsync(GreennFixtures.CardCancel02ContractPaid);

            var sub = Assert.Single(harness.Db.PlanSubscriptions);
            Assert.Equal(SubscriptionStatus.Active, sub.Status);
            var originalEndDate = sub.EndDate;

            // 2. Cancelamento sem reembolso ("Encerrar Assinatura" — card-cancel-03-contract-canceled, CurrentSaleStatus=paid)
            await SendAndRunAsync(GreennFixtures.CardCancel03ContractCanceled);

            harness.Db.Entry(sub).Reload();
            Assert.Equal(SubscriptionStatus.Active, sub.Status);
            Assert.Equal(originalEndDate, sub.EndDate);
            Assert.DoesNotContain(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Suspension);
            Assert.Empty(harness.Db.RefundRecords);

            // 3. Reembolso posterior (card-cancel-04-sale-refunded)
            await SendAndRunAsync(GreennFixtures.CardCancel04SaleRefunded);

            harness.Db.Entry(sub).Reload();
            Assert.Equal(SubscriptionStatus.Suspended, sub.Status);
            Assert.Single(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Suspension);

            var refundRecord = Assert.Single(harness.Db.RefundRecords);
            Assert.Equal(RefundOrigin.Reembolso, refundRecord.Origin);
            Assert.Null(refundRecord.HashCpf);
            Assert.Equal("example.com", refundRecord.EmailDomain);
        }

        [Fact]
        public async Task Derived_chargeback_suspends_subscription_and_SubscriptionLate_unpaid_marks_PastDue()
        {
            using var harness = new CheckoutTestHarness();
            await SeedGreennProductAsync(harness);

            // Provisiona compra real (Pix 04)
            Assert.IsType<OkObjectResult>(await PostGreennWebhookAsync(harness, GreennFixtures.LoadBytes(GreennFixtures.Pix04ContractPaid)));
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            var sub = Assert.Single(harness.Db.PlanSubscriptions);
            Assert.Equal(SubscriptionStatus.Active, sub.Status);

            // Atraso (SubscriptionLate): payload DERIVADO de pix-04-contract-paid com currentStatus = unpaid
            var lateNode = JsonNode.Parse(GreennFixtures.LoadText(GreennFixtures.Pix04ContractPaid))!.AsObject();
            lateNode["oldStatus"] = "paid";
            lateNode["currentStatus"] = "unpaid";
            lateNode["currentSale"]!["id"] = 10991111;
            Assert.IsType<OkObjectResult>(await PostGreennWebhookAsync(harness, Encoding.UTF8.GetBytes(lateNode.ToJsonString())));
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            harness.Db.Entry(sub).Reload();
            Assert.Equal(SubscriptionStatus.PastDue, sub.Status);

            // Chargeback: payload DERIVADO de pix-refund-01-sale-refunded com currentStatus = chargedback (sem Payload_Real — E10)
            var cbNode = JsonNode.Parse(GreennFixtures.LoadText(GreennFixtures.PixRefund01SaleRefunded))!.AsObject();
            cbNode["currentStatus"] = "chargedback";
            cbNode["sale"]!["status"] = "chargedback";
            Assert.IsType<OkObjectResult>(await PostGreennWebhookAsync(harness, Encoding.UTF8.GetBytes(cbNode.ToJsonString())));
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            harness.Db.Entry(sub).Reload();
            Assert.Equal(SubscriptionStatus.Suspended, sub.Status);
            Assert.Single(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Suspension);
        }
    }
}
