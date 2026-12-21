using System;
using System.Linq;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Services.Antifraud;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 7.8: Property 17 — O Gateway do evento propaga para o e-mail enfileirado.
    /// Validates: Requirements 9.1, 9.2
    /// </summary>
    public sealed class CheckoutEmailGatewayPropagationPropertyTests
    {
        private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
        {
            public StaticOptionsMonitor(T value) => CurrentValue = value;
            public T CurrentValue { get; }
            public T Get(string? name) => CurrentValue;
            public IDisposable? OnChange(Action<T, string?> listener) => null;
        }

        // Feature: migracao-gateway-greenn, Property 17: O Gateway do evento propaga para o e-mail enfileirado
        // Validates: Requirements 9.1, 9.2
        [Fact]
        public void Enqueued_emails_propagate_event_Gateway_and_never_hardcode_Kiwify()
        {
            using var harness = new CheckoutTestHarness();
            var blockOptions = new CheckoutOptions
            {
                HashCpfSecret = "secret-for-block-prop-test-12345",
                DefaultGateway = "Greenn",
                SupportEmail = "suporte@singularsystem.com.br"
            };
            var blockService = new PurchaseBlockService(
                harness.Db,
                new StaticOptionsMonitor<CheckoutOptions>(blockOptions),
                harness.Scheduler,
                harness.AuditTrail);

            var iter = 0;
            Prop.ForAll(
                Arb.Default.NonEmptyString(),
                Arb.Default.PositiveInt(),
                (rawGateway, seed) =>
                {
                    var seq = ++iter;
                    var gateway = new string(rawGateway.Get.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
                    if (string.IsNullOrWhiteSpace(gateway))
                    {
                        gateway = "Greenn";
                    }

                    if (gateway.Length > 30)
                    {
                        gateway = gateway[..30];
                    }

                    var productId = $"prod-{seq}-{seed.Get}";
                    harness.Db.CheckoutProductPlanMaps.Add(new CheckoutProductPlanMap
                    {
                        Id = Guid.NewGuid(),
                        Gateway = gateway,
                        ProductId = productId,
                        PlanType = PlanType.Standard,
                        QuotaDocuments = 5,
                        DefaultMaxUsers = 0,
                        Role = "AutonomousProfessional,Teacher",
                        PeriodMonths = 1
                    });
                    harness.Db.SaveChanges();

                    var emailsBefore = harness.Scheduler.EnqueuedEmails.Count;

                    // 1. ProvisioningService propaga Gateway do evento ao e-mail de primeiro acesso
                    var approvedEvent = new CheckoutEvent
                    {
                        Gateway = gateway,
                        ExternalOrderId = $"ord-{seq}-{seed.Get}",
                        ExternalSubscriptionId = $"sub-{seq}-{seed.Get}",
                        EventType = CheckoutEventType.OrderApproved,
                        BuyerEmail = $"prop-{seq}-{seed.Get}@example.com",
                        BuyerName = "Buyer Prop",
                        ProductId = productId
                    };

                    var txResult = harness.ProvisioningService
                        .ProvisionApprovedOrderInTransactionAsync(approvedEvent)
                        .GetAwaiter()
                        .GetResult();
                    harness.Db.SaveChanges();

                    harness.ProvisioningService
                        .ExecutePostCommitActionsAsync(approvedEvent, Guid.NewGuid(), txResult)
                        .GetAwaiter()
                        .GetResult();

                    // 2. PurchaseBlockService propaga Gateway do evento ao Aviso_Suporte
                    var blockedEvent = new CheckoutEvent
                    {
                        Gateway = gateway,
                        ExternalOrderId = $"blk-{seq}-{seed.Get}",
                        EventType = CheckoutEventType.OrderApproved,
                        BuyerEmail = $"blk-{seq}-{seed.Get}@example.com"
                    };

                    var decision = new PurchaseBlockDecision(
                        IsBlocked: true,
                        MatchedRefundRecordId: Guid.NewGuid(),
                        BlockedPurchaseId: Guid.NewGuid(),
                        AlreadyRefunded: false,
                        BlockedAtUtc: DateTime.UtcNow,
                        ReasonDiagnostic: "blocked_by_prior_refund");

                    blockService.EnqueueSupportAlertPostCommitAsync(blockedEvent, decision, Guid.NewGuid())
                        .GetAwaiter()
                        .GetResult();

                    var newEmails = harness.Scheduler.EnqueuedEmails.Skip(emailsBefore).ToList();
                    var welcomeEmail = newEmails.Single(e => e.EmailType == CheckoutEmailType.Welcome);
                    var supportEmail = newEmails.Single(e => e.EmailType == CheckoutEmailType.BlockedPurchaseSupportAlert);

                    var ok = string.Equals(welcomeEmail.Gateway, gateway, StringComparison.Ordinal)
                        && string.Equals(supportEmail.Gateway, gateway, StringComparison.Ordinal);

                    return ok.ToProperty()
                        .Label($"Expected Gateway='{gateway}', got Welcome='{welcomeEmail.Gateway}', Support='{supportEmail.Gateway}'.");
                }).QuickCheckThrowOnFailure();
        }

        [Fact]
        public async Task ResendFirstAccess_and_PublicAccountEmailJob_use_configured_DefaultGateway()
        {
            var customOpts = new CheckoutOptions
            {
                DefaultGateway = "Greenn",
                Kiwify = new KiwifyCheckoutOptions { WebhookToken = CheckoutTestHarness.DefaultSecret },
                Greenn = new GreennCheckoutOptions { WebhookToken = "greenn-secret" }
            };
            using var harness = new CheckoutTestHarness(customOptions: customOpts);

            var prov = new ProvisioningService(
                harness.Db,
                harness.UserManager,
                harness.RoleManager,
                harness.PlanResolver,
                harness.Scheduler,
                harness.ProvisioningLogger,
                checkoutOptions: Options.Create(customOpts));

            var user = new ApplicationUser
            {
                Id = Guid.NewGuid().ToString(),
                UserName = "resend@example.com",
                Email = "resend@example.com",
                EmailConfirmed = true,
                FullName = "Usuario Resend",
                MustChangePassword = true,
                IsActive = true
            };
            await harness.UserManager.CreateAsync(user);

            var (found, _) = await prov.ResendFirstAccessAsync(user.Id);
            Assert.True(found);
            var resendReq = Assert.Single(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.ResendFirstAccess);
            Assert.Equal("Greenn", resendReq.Gateway);

            user.MustChangePassword = false;
            await harness.UserManager.UpdateAsync(user);

            var publicJob = new PublicAccountEmailJob(
                harness.UserManager,
                prov,
                harness.Scheduler,
                new CapturingLogger<PublicAccountEmailJob>(),
                Options.Create(customOpts));

            await publicJob.ExecuteAsync(user.Email, PublicAccountEmailType.PasswordReset);
            var pwResetReq = Assert.Single(harness.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.PasswordReset);
            Assert.Equal("Greenn", pwResetReq.Gateway);
        }
    }
}
