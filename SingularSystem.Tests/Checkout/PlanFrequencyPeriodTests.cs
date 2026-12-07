using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Período da assinatura vindo de Subscription.plan.frequency (Kiwify), com fallback no periodMonths do mapeamento.
    /// </summary>
    public sealed class PlanFrequencyPeriodTests
    {
        private const string StdId = "ID-STANDARD";
        private const string GldId = "ID-GOLDEN";
        private const string SimpleMap = "{\"ID-STANDARD\":\"Standard\",\"ID-GOLDEN\":\"Golden\"}";
        private const string MonthlyMap =
            "{\"ID-STANDARD\":{\"planType\":\"Standard\",\"periodMonths\":1},\"ID-GOLDEN\":{\"planType\":\"Golden\",\"periodMonths\":1}}";

        private static readonly (string Frequency, int Months)[] Known =
        {
            ("monthly", 1), ("bimonthly", 2), ("quarterly", 3), ("semi-annually", 6), ("annually", 12)
        };

        private static CheckoutTestHarness CreateHarness(string map = SimpleMap)
        {
            var options = new CheckoutOptions
            {
                Kiwify = new KiwifyCheckoutOptions
                {
                    WebhookToken = CheckoutTestHarness.DefaultSecret,
                    SignatureParam = "signature",
                    HmacAlgorithm = "SHA1"
                },
                Retry = new CheckoutRetryOptions { Attempts = 3, DelaySeconds = 60 },
                EmailRetry = new CheckoutEmailRetryOptions { MaxAttempts = 5, InitialDelaySeconds = 30, MaxDelaySeconds = 480 },
                Alert = new CheckoutAlertOptions { WindowSeconds = 60 },
                TokenLifetimeHours = 24,
                FrontendUrl = "https://app.singularsystem.com.br",
                ProductPlanMap = map
            };
            return new CheckoutTestHarness(customOptions: options);
        }

        private static string RealPayload(string? frequencyJson, string eventType = "order_approved") =>
            "{\"webhook_event_type\":\"" + eventType + "\",\"order_id\":\"ord-1\",\"order_status\":\"paid\"," +
            "\"Customer\":{\"email\":\"a@exemplo.com\",\"full_name\":\"A\"}," +
            "\"Product\":{\"product_id\":\"p\",\"product_name\":\"P\"}," +
            "\"Subscription\":{\"id\":\"911a4730\",\"status\":\"active\",\"start_date\":\"2026-01-01\",\"next_payment\":\"2026-02-01\"," +
            "\"plan\":{\"id\":\"65caf0fa\",\"name\":\"Example P.\"" +
            (frequencyJson is null ? "" : ",\"frequency\":" + frequencyJson) + ",\"qty_charges\":0}}," +
            "\"subscription_id\":\"911a4730\"}";

        private static CheckoutEvent ParseJson(string json) =>
            new KiwifyGatewayAdapter(new KiwifyCheckoutOptions { WebhookToken = "x" })
                .Parse(Encoding.UTF8.GetBytes(json));

        private static object Payload(string eventType, string orderId, string email, string? productId, string? frequency) => new
        {
            order_id = orderId,
            webhook_event_type = eventType,
            order_status = "paid",
            Customer = new { email, full_name = "Cliente" },
            Product = productId is null ? null : new { product_id = productId },
            Subscription = frequency is null
                ? null
                : new { id = "sub-" + orderId, plan = new { id = "pl", name = "n", frequency, qty_charges = 0 } }
        };

        private static async Task SendAsync(CheckoutTestHarness h, object payload)
        {
            await h.SendSignedWebhookAsync(payload);
            await h.DrainEnqueuedJobsAsync(alsoDrainEmails: false);
        }

        private static void AssertApprox(DateTime expected, DateTime? actual, double toleranceSeconds = 60)
        {
            Assert.True(actual.HasValue, "EndDate ausente");
            var diff = Math.Abs((actual!.Value - expected).TotalSeconds);
            Assert.True(diff < toleranceSeconds, $"EndDate={actual:O}, esperado≈{expected:O} (diff={diff}s)");
        }

        // ---------- Adaptador ----------

        [Theory]
        [InlineData("monthly", 1)]
        [InlineData("bimonthly", 2)]
        [InlineData("quarterly", 3)]
        [InlineData("semi-annually", 6)]
        [InlineData("annually", 12)]
        [InlineData("Annually", 12)]
        [InlineData("QUARTERLY", 3)]
        public void Adapter_maps_frequency_to_months(string frequency, int months)
        {
            var ev = ParseJson(RealPayload(JsonSerializer.Serialize(frequency)));
            Assert.Equal(months, ev.PlanPeriodMonths);
            Assert.Equal(frequency, ev.PlanFrequency);
        }

        [Theory]
        [InlineData("\"weekly\"")]
        [InlineData("\"every-other-day\"")]
        [InlineData("\"\"")]
        [InlineData("null")]
        [InlineData("123")]
        [InlineData(null)]
        public void Adapter_returns_null_for_weekly_unknown_or_absent_frequency(string? frequencyJson)
        {
            var ev = ParseJson(RealPayload(frequencyJson));
            Assert.Null(ev.PlanPeriodMonths);
        }

        [Theory]
        [InlineData("{\"webhook_event_type\":\"order_approved\",\"order_id\":\"o\",\"Customer\":{\"email\":\"a@b.com\"},\"Product\":{\"product_id\":\"p\"}}")]
        [InlineData("{\"webhook_event_type\":\"order_approved\",\"order_id\":\"o\",\"Subscription\":null}")]
        [InlineData("{\"webhook_event_type\":\"order_approved\",\"order_id\":\"o\",\"Subscription\":{\"id\":\"s\",\"plan\":null}}")]
        [InlineData("{\"webhook_event_type\":\"order_approved\",\"order_id\":\"o\",\"Subscription\":{\"id\":\"s\"}}")]
        [InlineData("{\"webhook_event_type\":\"order_approved\",\"order_id\":\"o\",\"Subscription\":\"texto\"}")]
        [InlineData("{\"webhook_event_type\":\"order_approved\",\"order_id\":\"o\",\"Subscription\":{\"plan\":\"x\"}}")]
        public void Adapter_returns_null_without_exception_when_subscription_or_plan_missing(string json)
        {
            var ev = ParseJson(json);
            Assert.Null(ev.PlanPeriodMonths);
            Assert.Null(ev.PlanFrequency);
        }

        // ---------- Provisionamento ----------

        [Theory]
        [InlineData("annually", 12)]
        [InlineData("quarterly", 3)]
        [InlineData("monthly", 1)]
        public async Task Purchase_with_frequency_sets_end_date_by_frequency_with_single_product(string frequency, int months)
        {
            using var h = CreateHarness();
            var before = DateTime.UtcNow;

            await SendAsync(h, Payload("order_approved", "ord-f", "f@exemplo.com", StdId, frequency));

            var sub = h.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.Equal(PlanType.Standard, sub.PlanType);
            AssertApprox(before.AddMonths(months), sub.EndDate);
        }

        [Fact]
        public async Task Purchase_without_subscription_plan_falls_back_to_mapping_one_month()
        {
            using var h = CreateHarness();
            var before = DateTime.UtcNow;

            await SendAsync(h, Payload("order_approved", "ord-n", "n@exemplo.com", StdId, null));

            AssertApprox(before.AddMonths(1), h.Db.PlanSubscriptions.AsNoTracking().Single().EndDate);
        }

        [Fact]
        public async Task Weekly_frequency_is_ignored_and_falls_back_to_mapping()
        {
            using var h = CreateHarness(MonthlyMap);
            var before = DateTime.UtcNow;

            await SendAsync(h, Payload("order_approved", "ord-w", "w@exemplo.com", StdId, "weekly"));

            AssertApprox(before.AddMonths(1), h.Db.PlanSubscriptions.AsNoTracking().Single().EndDate);
        }

        [Fact]
        public async Task Frequency_wins_over_mapping_period_months()
        {
            using var h = CreateHarness(MonthlyMap);
            var before = DateTime.UtcNow;

            await SendAsync(h, Payload("order_approved", "ord-w2", "w2@exemplo.com", StdId, "annually"));

            AssertApprox(before.AddMonths(12), h.Db.PlanSubscriptions.AsNoTracking().Single().EndDate);
        }

        // ---------- Renovação ----------

        [Fact]
        public async Task Renewed_with_annual_frequency_extends_twelve_months_even_if_mapping_says_one()
        {
            using var h = CreateHarness(MonthlyMap);
            await SendAsync(h, Payload("order_approved", "ord-r", "r@exemplo.com", StdId, "monthly"));

            var before = DateTime.UtcNow;
            await SendAsync(h, Payload("subscription_renewed", "ord-r", "r@exemplo.com", StdId, "annually"));

            AssertApprox(before.AddMonths(12), h.Db.PlanSubscriptions.AsNoTracking().Single().EndDate);
        }

        [Fact]
        public async Task Renewed_without_frequency_and_mapped_product_uses_mapping()
        {
            using var h = CreateHarness(MonthlyMap);
            await SendAsync(h, Payload("order_approved", "ord-r2", "r2@exemplo.com", StdId, "annually"));

            var before = DateTime.UtcNow;
            await SendAsync(h, Payload("subscription_renewed", "ord-r2", "r2@exemplo.com", StdId, null));

            AssertApprox(before.AddMonths(1), h.Db.PlanSubscriptions.AsNoTracking().Single().EndDate);
        }

        [Fact]
        public async Task Renewed_without_mapping_and_without_frequency_keeps_previous_period()
        {
            using var h = CreateHarness(MonthlyMap);
            await SendAsync(h, Payload("order_approved", "ord-r3", "r3@exemplo.com", StdId, "annually"));

            var before = DateTime.UtcNow;
            await SendAsync(h, Payload("subscription_renewed", "ord-r3", "r3@exemplo.com", null, null));

            AssertApprox(before.AddMonths(12), h.Db.PlanSubscriptions.AsNoTracking().Single().EndDate);
        }

        // ---------- Upgrade (Fluxo 2) ----------

        [Fact]
        public async Task Upgrade_standard_monthly_to_golden_annual_ends_golden_twelve_months()
        {
            using var h = CreateHarness();
            const string email = "up@exemplo.com";
            await SendAsync(h, Payload("order_approved", "ord-u1", email, StdId, "monthly"));
            Assert.Equal(PlanType.Standard, h.Db.PlanSubscriptions.AsNoTracking().Single().PlanType);

            var before = DateTime.UtcNow;
            await SendAsync(h, Payload("order_approved", "ord-u2", email, GldId, "annually"));

            Assert.Single(h.Db.Users.AsNoTracking().ToList());
            var sub = h.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.Equal(PlanType.Golden, sub.PlanType);
            AssertApprox(before.AddMonths(12), sub.EndDate);
        }

        // ---------- Propriedade ----------

        [Property(MaxTest = 100)]
        public void End_date_is_between_now_plus_N_months_and_one_minute_margin(byte seed)
        {
            var (frequency, months) = Known[seed % Known.Length];
            using var h = CreateHarness(MonthlyMap);
            var before = DateTime.UtcNow;

            SendAsync(h, Payload("order_approved", "ord-p-" + seed, $"p{seed}@exemplo.com", StdId, frequency))
                .GetAwaiter().GetResult();

            var end = h.Db.PlanSubscriptions.AsNoTracking().Single().EndDate;
            Assert.True(end.HasValue);
            Assert.InRange(end!.Value, before.AddMonths(months), DateTime.UtcNow.AddMonths(months).AddMinutes(1));
        }
    }
}
