using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using FsCheck;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 9.3: Property 15 — Com o Segredo_Hash_CPF vazio, nenhuma compra é bloqueada por CPF.
    /// Validates: Requirements 7.2, 7.3, 13.8
    /// </summary>
    public sealed class HashCpfSecretEmptyPropertyTests
    {
        private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
        {
            public StaticOptionsMonitor(T value) => CurrentValue = value;
            public T CurrentValue { get; }
            public T Get(string? name) => CurrentValue;
            public IDisposable? OnChange(Action<T, string?> listener) => null;
        }

        // Feature: migracao-gateway-greenn, Property 15: Com o Segredo_Hash_CPF vazio, nenhuma compra é bloqueada por CPF
        // Validates: Requirements 7.2, 7.3
        [Fact]
        public void Greenn_purchase_with_valid_CPF_and_empty_HashCpfSecret_is_always_provisioned_without_block_or_support_alert()
        {
            var opts = new CheckoutOptions
            {
                HashCpfSecret = string.Empty,
                Kiwify = new KiwifyCheckoutOptions { WebhookToken = CheckoutTestHarness.DefaultSecret },
                Greenn = new GreennCheckoutOptions { WebhookToken = CheckoutTestHarness.DefaultGreennSecret }
            };

            using var harness = new CheckoutTestHarness(customOptions: opts);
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
            harness.Db.RefundRecords.Add(new RefundRecord
            {
                Id = Guid.NewGuid(),
                ExternalOrderId = "prior-refund-1",
                TenantId = "prior-tenant",
                HashCpf = "some-prior-hash",
                EmailDomain = "example.com",
                Origin = RefundOrigin.Reembolso,
                OccurredAtUtc = DateTime.UtcNow.AddDays(-5)
            });
            harness.Db.SaveChanges();

            var monitor = new StaticOptionsMonitor<CheckoutOptions>(opts);
            var hashService = new HashCpfService(monitor);
            var blockService = new PurchaseBlockService(harness.Db, monitor, harness.Scheduler, harness.AuditTrail);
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
                purchaseBlockService: blockService);

            var template = GreennFixtures.LoadText(GreennFixtures.CardCancel02ContractPaid);
            var seq = 0;

            Prop.ForAll(Arb.Default.PositiveInt(), seed =>
            {
                var i = ++seq;
                var cpfDigits = (10000000000L + (Math.Abs((long)seed.Get * 104729L) % 89999999999L)).ToString();
                var email = $"p15.{i}.{seed.Get}@example.com";
                var saleId = 10920000 + i;
                var contractId = 630000 + i;

                var node = JsonNode.Parse(template)!.AsObject();
                node["currentSale"]!["id"] = saleId;
                node["contract"]!["id"] = contractId;
                node["client"]!["email"] = email;
                node["client"]!["cpf_cnpj"] = $"{cpfDigits[..3]}.{cpfDigits[3..6]}.{cpfDigits[6..9]}-{cpfDigits[9..]}";

                var rawBytes = Encoding.UTF8.GetBytes(node.ToJsonString());
                var audit = harness.AuditTrail
                    .RecordReceptionAsync("Greenn", saleId.ToString(), "order_approved", null, CheckoutAuditEvent.ResultAceito, rawBytes)
                    .GetAwaiter().GetResult();

                var emailsBefore = harness.Scheduler.EnqueuedEmails.Count;
                job.ExecuteAsync(audit.Id, $"job-p15-{i}").GetAwaiter().GetResult();

                var userCreated = harness.Db.Users.Any(u => u.Email == email);
                var subCreated = harness.Db.PlanSubscriptions.Any(s => s.ExternalPaymentId == contractId.ToString());
                var noBlocked = !harness.Db.BlockedPurchases.Any();
                var newEmails = harness.Scheduler.EnqueuedEmails.Skip(emailsBefore).ToList();
                var noSupportAlert = !newEmails.Any(e => e.EmailType == CheckoutEmailType.BlockedPurchaseSupportAlert);
                var welcomeSent = newEmails.Count(e => e.EmailType == CheckoutEmailType.Welcome) == 1;

                return (userCreated && subCreated && noBlocked && noSupportAlert && welcomeSent).ToProperty()
                    .Label($"i={i} user={userCreated} sub={subCreated} noBlocked={noBlocked} noSupport={noSupportAlert} welcome={welcomeSent}");
            }).QuickCheckThrowOnFailure();
        }
    }
}
