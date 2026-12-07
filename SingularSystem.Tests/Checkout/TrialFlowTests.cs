using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Teste grátis de 7 dias (Kiwify): subscription_trial_started / subscription_trial_canceled
    /// e ligação das cobranças futuras pelo subscription_id.
    /// </summary>
    public sealed class TrialFlowTests
    {
        private const string SubId = "sub-trial-0001";
        private const string Email = "trial@exemplo.com";
        private const string TrialEnd = "2026-12-20T12:00:00.000Z";

        private static object TrialPayload(string eventType, string status = "trial") => new
        {
            webhook_event_type = eventType,
            order_id = (string?)null,
            order_ref = (string?)null,
            order_status = status,
            subscription_id = SubId,
            Customer = new { email = Email, full_name = "Cliente Trial" },
            Product = new { product_id = "kiwify-plan-standard" },
            Subscription = new { id = SubId, trial_start = "2026-12-13T12:00:00.000Z", trial_end = TrialEnd }
        };

        private static object LaterPayload(string eventType, string orderId, string email = "outro-email@exemplo.com") => new
        {
            webhook_event_type = eventType,
            order_id = orderId,
            order_status = "paid",
            subscription_id = SubId,
            Customer = new { email = Email, full_name = "Cliente Trial" },
            Product = new { product_id = "kiwify-plan-standard" },
            Subscription = new { id = SubId }
        };

        private static KiwifyGatewayAdapter NewAdapter() => new(new KiwifyCheckoutOptions { WebhookToken = "x" });

        private static CheckoutEvent Parse(object payload) =>
            NewAdapter().Parse(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));

        private static async Task Send(CheckoutTestHarness h, object payload)
        {
            var resp = await h.SendSignedWebhookAsync(payload);
            Assert.IsType<OkObjectResult>(resp);
            await h.DrainEnqueuedJobsAsync(alsoDrainEmails: false);
        }

        // ---------- Adaptador ----------

        [Fact]
        public void Adapter_maps_trial_started_with_subscription_id_and_trial_end()
        {
            var ev = Parse(TrialPayload("subscription_trial_started"));

            Assert.Equal(CheckoutEventType.SubscriptionTrialStarted, ev.EventType);
            Assert.Equal(SubId, ev.ExternalOrderId);
            Assert.Equal(SubId, ev.ExternalSubscriptionId);
            Assert.Equal(DateTime.Parse("2026-12-20T12:00:00Z").ToUniversalTime(), ev.TrialEndUtc);
        }

        [Fact]
        public void Adapter_maps_trial_canceled()
        {
            var ev = Parse(TrialPayload("subscription_trial_canceled", "canceled"));

            Assert.Equal(CheckoutEventType.SubscriptionTrialCanceled, ev.EventType);
            Assert.Equal(SubId, ev.ExternalOrderId);
            Assert.Equal(SubId, ev.ExternalSubscriptionId);
        }

        [Fact]
        public void Adapter_renewed_with_new_order_id_keeps_same_subscription_id()
        {
            var ev = Parse(LaterPayload("subscription_renewed", "ord-first-charge"));

            Assert.Equal(CheckoutEventType.SubscriptionRenewed, ev.EventType);
            Assert.Equal("ord-first-charge", ev.ExternalOrderId);
            Assert.Equal(SubId, ev.ExternalSubscriptionId);
            Assert.Null(ev.TrialEndUtc);
        }

        [Fact]
        public void Adapter_leaves_subscription_id_null_when_absent()
        {
            var ev = Parse(new
            {
                webhook_event_type = "order_approved",
                order_id = "ord-1",
                Customer = new { email = Email },
                Product = new { product_id = "p" }
            });

            Assert.Null(ev.ExternalSubscriptionId);
            Assert.Equal("ord-1", ev.ExternalOrderId);
        }

        [Fact]
        public void Event_type_codes_roundtrip_and_old_values_are_unchanged()
        {
            Assert.Equal(CheckoutEventType.SubscriptionTrialStarted,
                CheckoutEventTypeExtensions.FromNormalizedCode("subscription_trial_started"));
            Assert.Equal("subscription_trial_canceled", CheckoutEventType.SubscriptionTrialCanceled.ToNormalizedCode());
            Assert.Equal(6, (int)CheckoutEventType.SubscriptionLate);
            Assert.Equal(7, (int)CheckoutEventType.SubscriptionTrialStarted);
            Assert.Equal(8, (int)CheckoutEventType.SubscriptionTrialCanceled);
        }

        // ---------- Provisionamento ----------

        [Fact]
        public async Task Trial_started_creates_account_and_active_subscription_ending_at_trial_end_with_one_welcome_email()
        {
            using var h = new CheckoutTestHarness();

            await Send(h, TrialPayload("subscription_trial_started"));

            var user = h.Db.Users.AsNoTracking().Single();
            var sub = h.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.Equal(Email, user.Email);
            Assert.Equal(SubscriptionStatus.Active, sub.Status);
            Assert.Equal(SubId, sub.ExternalPaymentId);
            Assert.NotNull(sub.EndDate);
            Assert.Equal(DateTime.Parse(TrialEnd).ToUniversalTime(), sub.EndDate!.Value);
            Assert.Single(h.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Welcome);
        }

        [Fact]
        public async Task Trial_started_without_trial_end_falls_back_to_seven_days()
        {
            using var h = new CheckoutTestHarness();
            var payload = new
            {
                webhook_event_type = "subscription_trial_started",
                order_id = (string?)null,
                subscription_id = SubId,
                Customer = new { email = Email, full_name = "Cliente Trial" },
                Product = new { product_id = "kiwify-plan-standard" }
            };

            var before = DateTime.UtcNow;
            await Send(h, payload);

            var sub = h.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.InRange((sub.EndDate!.Value - before).TotalDays, 6.99, 7.01);
        }

        [Fact]
        public async Task Trial_started_resend_is_idempotent()
        {
            using var h = new CheckoutTestHarness();

            await Send(h, TrialPayload("subscription_trial_started"));
            await Send(h, TrialPayload("subscription_trial_started"));

            Assert.Single(h.Db.Users.AsNoTracking().ToList());
            Assert.Single(h.Db.PlanSubscriptions.AsNoTracking().ToList());
            Assert.Single(h.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Welcome);
            Assert.Single(h.Db.ProcessedCheckoutEvents.AsNoTracking().ToList());
        }

        // ---------- Transições ----------

        [Fact]
        public async Task First_charge_renewed_with_new_order_id_renews_trial_subscription_without_creating_another()
        {
            using var h = new CheckoutTestHarness();
            await Send(h, TrialPayload("subscription_trial_started"));
            var originalId = h.Db.PlanSubscriptions.AsNoTracking().Single().ID;

            await Send(h, LaterPayload("subscription_renewed", "ord-first-charge"));

            var sub = h.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.Equal(originalId, sub.ID);
            Assert.Equal(SubscriptionStatus.Active, sub.Status);
            Assert.True(sub.EndDate!.Value > DateTime.UtcNow.AddDays(20));
            Assert.Single(h.Db.Users.AsNoTracking().ToList());
        }

        [Fact]
        public async Task First_charge_order_approved_after_trial_extends_without_duplicate_or_welcome_or_upgrade_email()
        {
            using var h = new CheckoutTestHarness();
            await Send(h, TrialPayload("subscription_trial_started"));
            var original = h.Db.PlanSubscriptions.AsNoTracking().Single();
            var emailsBefore = h.Scheduler.EnqueuedEmails.Count;

            await Send(h, LaterPayload("order_approved", "ord-first-charge", Email));

            var sub = h.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.Equal(original.ID, sub.ID);
            Assert.Equal(SubscriptionStatus.Active, sub.Status);
            Assert.Equal(SubId, sub.ExternalPaymentId);
            Assert.True(sub.EndDate!.Value >= original.EndDate!.Value);
            Assert.Single(h.Db.Users.AsNoTracking().ToList());
            Assert.Equal(emailsBefore, h.Scheduler.EnqueuedEmails.Count);
            Assert.DoesNotContain(h.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.UpgradeConfirmation);
            Assert.Single(h.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Welcome);
        }

        [Fact]
        public async Task Trial_canceled_suspends_subscription_like_subscription_canceled()
        {
            using var h = new CheckoutTestHarness();
            await Send(h, TrialPayload("subscription_trial_started"));

            await Send(h, TrialPayload("subscription_trial_canceled", "canceled"));

            var sub = h.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.Equal(SubscriptionStatus.Suspended, sub.Status);
            Assert.Contains(h.Scheduler.EnqueuedEmails, e => e.EmailType == CheckoutEmailType.Suspension);
        }

        [Fact]
        public async Task Trial_canceled_without_subscription_has_zero_effect_and_returns_ok()
        {
            using var h = new CheckoutTestHarness();

            await Send(h, TrialPayload("subscription_trial_canceled", "canceled"));

            Assert.Empty(h.Db.PlanSubscriptions.AsNoTracking().ToList());
            Assert.Empty(h.Db.Users.AsNoTracking().ToList());
            Assert.Empty(h.Scheduler.EnqueuedEmails);
            Assert.Single(h.Db.CheckoutAuditEvents.AsNoTracking().ToList());
        }

        [Fact]
        public async Task Subscription_late_after_trial_finds_subscription_by_subscription_id_and_marks_past_due()
        {
            using var h = new CheckoutTestHarness();
            await Send(h, TrialPayload("subscription_trial_started"));

            await Send(h, LaterPayload("subscription_late", "ord-declined"));

            Assert.Equal(SubscriptionStatus.PastDue, h.Db.PlanSubscriptions.AsNoTracking().Single().Status);
        }

        [Fact]
        public async Task Subscription_canceled_after_trial_finds_subscription_by_subscription_id()
        {
            using var h = new CheckoutTestHarness();
            await Send(h, TrialPayload("subscription_trial_started"));

            await Send(h, LaterPayload("subscription_canceled", "ord-exhausted"));

            Assert.Equal(SubscriptionStatus.Suspended, h.Db.PlanSubscriptions.AsNoTracking().Single().Status);
        }
    }
}
