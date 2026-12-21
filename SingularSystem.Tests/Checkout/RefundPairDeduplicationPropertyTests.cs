using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FsCheck;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 9.2: Property 14 — O par Sale+Contract do mesmo reembolso produz efeito único,
    /// usando agendador de teste SEM dedup e as fixtures reais Pix (<c>pix-refund-01/02</c>)
    /// e cartão (<c>card-refund-01/02</c>) nas duas ordens de entrega.
    /// Também documenta e verifica o comportamento atual do <see cref="RefundSeriesAlertService"/> com segredo vazio.
    /// Validates: Requirements 6.4, 6.19, 6.20, 6.21, 7.2, 13.7
    /// </summary>
    public sealed class RefundPairDeduplicationPropertyTests
    {
        private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
        {
            public StaticOptionsMonitor(T value) => CurrentValue = value;
            public T CurrentValue { get; }
            public T Get(string? name) => CurrentValue;
            public IDisposable? OnChange(Action<T, string?> listener) => null;
        }

        private sealed class NoDedupTestScheduler : ICheckoutJobScheduler
        {
            public List<CheckoutEmailDispatchRequest> AllEnqueuedEmails { get; } = new();

            public string EnqueueProcessEvent(Guid auditEventId, CheckoutIdempotencyKey key) =>
                CheckoutJobIds.ForEvent(key.Gateway, key.ExternalOrderId, key.EventType);

            public string EnqueueEmail(CheckoutEmailDispatchRequest request)
            {
                AllEnqueuedEmails.Add(request);
                return Guid.NewGuid().ToString("N");
            }

            public string EnqueueInternalAlert(string externalOrderId, Guid auditEventId, string sanitizedReason, int totalAttempts) =>
                Guid.NewGuid().ToString("N");

            public string EnqueueReprocessBlockedPurchase(Guid blockedPurchaseId, string? adminUserId) =>
                Guid.NewGuid().ToString("N");
        }

        // Feature: migracao-gateway-greenn, Property 14: O par Sale+Contract do mesmo reembolso produz efeito único
        // Validates: Requirements 6.19, 6.20, 6.21, 7.2
        [Fact]
        public void Refund_pair_Sale_and_Contract_in_either_order_produces_single_suspension_single_email_and_single_RefundRecord()
        {
            using var harness = new CheckoutTestHarness();
            var pixSaleTemplate = GreennFixtures.LoadText(GreennFixtures.PixRefund01SaleRefunded);
            var pixContractTemplate = GreennFixtures.LoadText(GreennFixtures.PixRefund02ContractCanceled);
            var cardSaleTemplate = GreennFixtures.LoadText(GreennFixtures.CardRefund01SaleRefunded);
            var cardContractTemplate = GreennFixtures.LoadText(GreennFixtures.CardRefund02ContractCanceled);
            var counter = 0;

            Prop.ForAll(
                Arb.Default.Bool(),
                Arb.Default.Bool(),
                Arb.Default.Bool(),
                (useCardFixture, saleFirst, withHashCpfSecret) =>
                {
                    var seq = ++counter;
                    var saleNode = JsonNode.Parse(useCardFixture ? cardSaleTemplate : pixSaleTemplate)!.AsObject();
                    var contractNode = JsonNode.Parse(useCardFixture ? cardContractTemplate : pixContractTemplate)!.AsObject();

                    var contractId = 610000 + seq;
                    var saleId = 10910000 + seq;
                    var buyerEmail = $"refund.p14.{seq}@gmail.com";
                    var uniqueCpf = (20000000000L + seq).ToString();

                    saleNode["sale"]!["id"] = saleId;
                    saleNode["client_has_contract_id"] = contractId;
                    saleNode["client"]!["email"] = buyerEmail;
                    saleNode["client"]!["cpf_cnpj"] = uniqueCpf;

                    contractNode["currentSale"]!["id"] = saleId;
                    contractNode["contract"]!["id"] = contractId;
                    contractNode["client"]!["email"] = buyerEmail;
                    contractNode["client"]!["cpf_cnpj"] = uniqueCpf;

                    var opts = new CheckoutOptions
                    {
                        HashCpfSecret = withHashCpfSecret ? "secret-p14-active-key-1234567890" : string.Empty,
                        Kiwify = harness.Options.Kiwify,
                        Greenn = harness.Options.Greenn
                    };

                    var monitor = new StaticOptionsMonitor<CheckoutOptions>(opts);
                    var noDedupScheduler = new NoDedupTestScheduler();
                    var hashService = new HashCpfService(monitor);
                    var refundService = new RefundRecordService(harness.Db, monitor, harness.AuditTrail);
                    var alertService = new RefundSeriesAlertService(harness.Db, monitor, harness.AuditTrail);

                    var job = new ProcessCheckoutEventJob(
                        harness.Db,
                        harness.AdapterSelector,
                        harness.AuditTrail,
                        harness.ProvisioningService,
                        harness.TransitionService,
                        noDedupScheduler,
                        Options.Create(opts),
                        harness.ProcessJobLogger,
                        hashCpfService: hashService,
                        refundRecordService: refundService,
                        refundAlertService: alertService);

                    var tenantId = $"tenant-p14-{seq}";
                    harness.Db.PlanSubscriptions.Add(new PlanSubscription
                    {
                        ID = Guid.NewGuid(),
                        TenantId = tenantId,
                        PlanType = PlanType.Standard,
                        Status = SubscriptionStatus.Active,
                        QuotaDocuments = 5,
                        ExternalPaymentId = contractId.ToString(),
                        StartDate = DateTime.UtcNow.AddDays(-2),
                        EndDate = DateTime.UtcNow.AddDays(28),
                        CreatedAt = DateTime.UtcNow.AddDays(-2)
                    });
                    harness.Db.SaveChanges();

                    var saleBytes = Encoding.UTF8.GetBytes(saleNode.ToJsonString());
                    var contractBytes = Encoding.UTF8.GetBytes(contractNode.ToJsonString());

                    var saleAudit = harness.AuditTrail
                        .RecordReceptionAsync("Greenn", saleId.ToString(), "order_refunded", null, CheckoutAuditEvent.ResultAceito, saleBytes)
                        .GetAwaiter().GetResult();
                    var contractAudit = harness.AuditTrail
                        .RecordReceptionAsync("Greenn", saleId.ToString(), "subscription_canceled", null, CheckoutAuditEvent.ResultAceito, contractBytes)
                        .GetAwaiter().GetResult();

                    if (saleFirst)
                    {
                        job.ExecuteAsync(saleAudit.Id, $"job-sale-{seq}").GetAwaiter().GetResult();
                        job.ExecuteAsync(contractAudit.Id, $"job-contract-{seq}").GetAwaiter().GetResult();
                    }
                    else
                    {
                        job.ExecuteAsync(contractAudit.Id, $"job-contract-{seq}").GetAwaiter().GetResult();
                        job.ExecuteAsync(saleAudit.Id, $"job-sale-{seq}").GetAwaiter().GetResult();
                    }

                    var sub = harness.Db.PlanSubscriptions.Single(s => s.TenantId == tenantId);
                    var suspensionEmails = noDedupScheduler.AllEnqueuedEmails.Count(e => e.EmailType == CheckoutEmailType.Suspension);
                    var refunds = harness.Db.RefundRecords.Where(r => r.TenantId == tenantId).ToList();

                    var hashOk = refunds.Count == 1 && (withHashCpfSecret
                        ? !string.IsNullOrWhiteSpace(refunds[0].HashCpf)
                        : refunds[0].HashCpf is null);

                    var ok = sub.Status == SubscriptionStatus.Suspended
                        && suspensionEmails == 1
                        && refunds.Count == 1
                        && refunds[0].Origin == RefundOrigin.Reembolso
                        && refunds[0].EmailDomain == "gmail.com"
                        && hashOk
                        && !harness.Db.RefundSeriesAlerts.Any();

                    return ok.ToProperty()
                        .Label($"seq={seq} card={useCardFixture} saleFirst={saleFirst} secret={withHashCpfSecret} => status={sub.Status} emails={suspensionEmails} refunds={refunds.Count}");
                }).QuickCheckThrowOnFailure();
        }

        [Fact]
        public async Task RefundSeriesAlert_with_empty_HashCpfSecret_never_fires_by_CPF_key_but_fires_for_non_common_email_domain()
        {
            var opts = new CheckoutOptions
            {
                HashCpfSecret = string.Empty,
                Kiwify = new KiwifyCheckoutOptions { WebhookToken = CheckoutTestHarness.DefaultSecret },
                Greenn = new GreennCheckoutOptions { WebhookToken = CheckoutTestHarness.DefaultGreennSecret }
            };

            using var harness = new CheckoutTestHarness(customOptions: opts);
            var monitor = new StaticOptionsMonitor<CheckoutOptions>(opts);
            var noDedupScheduler = new NoDedupTestScheduler();
            var hashService = new HashCpfService(monitor);
            var refundService = new RefundRecordService(harness.Db, monitor, harness.AuditTrail);
            var alertService = new RefundSeriesAlertService(harness.Db, monitor, harness.AuditTrail);

            var job = new ProcessCheckoutEventJob(
                harness.Db,
                harness.AdapterSelector,
                harness.AuditTrail,
                harness.ProvisioningService,
                harness.TransitionService,
                noDedupScheduler,
                Options.Create(opts),
                harness.ProcessJobLogger,
                hashCpfService: hashService,
                refundRecordService: refundService,
                refundAlertService: alertService);

            harness.Db.PlanSubscriptions.AddRange(
                new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = "t-dom-1",
                    PlanType = PlanType.Standard,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = 5,
                    ExternalPaymentId = "620001",
                    StartDate = DateTime.UtcNow.AddDays(-2),
                    EndDate = DateTime.UtcNow.AddDays(28),
                    CreatedAt = DateTime.UtcNow.AddDays(-2)
                },
                new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = "t-dom-2",
                    PlanType = PlanType.Standard,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = 5,
                    ExternalPaymentId = "620002",
                    StartDate = DateTime.UtcNow.AddDays(-2),
                    EndDate = DateTime.UtcNow.AddDays(28),
                    CreatedAt = DateTime.UtcNow.AddDays(-2)
                });
            await harness.Db.SaveChangesAsync();

            for (var i = 1; i <= 2; i++)
            {
                var node = JsonNode.Parse(GreennFixtures.LoadText(GreennFixtures.PixRefund01SaleRefunded))!.AsObject();
                node["sale"]!["id"] = 10950000 + i;
                node["client_has_contract_id"] = 620000 + i;
                node["client"]!["email"] = $"pessoa{i}@corporativo-nao-comum.example.com";

                var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
                var audit = await harness.AuditTrail.RecordReceptionAsync(
                    "Greenn", (10950000 + i).ToString(), "order_refunded", null, CheckoutAuditEvent.ResultAceito, bytes);
                await job.ExecuteAsync(audit.Id, $"job-dom-{i}");
            }

            var records = harness.Db.RefundRecords.ToList();
            Assert.Equal(2, records.Count);
            Assert.All(records, r =>
            {
                Assert.Null(r.HashCpf);
                Assert.Equal("corporativo-nao-comum.example.com", r.EmailDomain);
            });

            var alerts = harness.Db.RefundSeriesAlerts.ToList();
            Assert.DoesNotContain(alerts, a => a.KeyType == RefundAlertKeyType.Cpf);
            var domainAlert = Assert.Single(alerts, a => a.KeyType == RefundAlertKeyType.Domain);
            Assert.Equal("corporativo-nao-comum.example.com", domainAlert.KeyValue);
        }
    }
}
