using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Planos Standard/Golden vendidos em ciclos mensal, trimestral e anual (6 produtos Kiwify),
    /// mapeados via <c>Checkout:ProductPlanMap</c> com <c>periodMonths</c>.
    /// </summary>
    public sealed class BillingCyclePlansTests
    {
        private const string CycleMapJson =
            "{\"PROD-STD-ANUAL\":{\"planType\":\"Standard\",\"periodMonths\":12}," +
            "\"PROD-GLD-TRI\":{\"planType\":\"Golden\",\"periodMonths\":3}," +
            "\"PROD-STD-MENSAL\":\"Standard\"}";

        private static CheckoutTestHarness CreateHarness()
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
                ProductPlanMap = CycleMapJson
            };
            return new CheckoutTestHarness(customOptions: options);
        }

        private static async Task SendAndDrainAsync(CheckoutTestHarness h, string eventType, string orderId, string email, string productId)
        {
            await h.SendSignedWebhookAsync(new
            {
                order_id = orderId,
                webhook_event_type = eventType,
                order_status = "paid",
                Customer = new { email, full_name = "Cliente Ciclo" },
                Product = new { product_id = productId }
            });
            await h.DrainEnqueuedJobsAsync(alsoDrainEmails: false);
        }

        private static void AssertApprox(DateTime expected, DateTime? actual, double toleranceSeconds = 60)
        {
            Assert.True(actual.HasValue, "EndDate ausente");
            var diff = Math.Abs((actual!.Value - expected).TotalSeconds);
            Assert.True(diff < toleranceSeconds, $"EndDate={actual:O}, esperado≈{expected:O} (diff={diff}s)");
        }

        [Theory]
        [InlineData("PROD-STD-ANUAL", PlanType.Standard, 12, 5)]
        [InlineData("PROD-GLD-TRI", PlanType.Golden, 3, 0)]
        [InlineData("PROD-STD-MENSAL", PlanType.Standard, 1, 5)]
        public async Task Resolver_maps_each_cycle_product_to_plan_period_and_roles(
            string productId, PlanType expectedPlan, int expectedMonths, int expectedQuota)
        {
            using var h = CreateHarness();

            var map = await h.PlanResolver.ResolveAsync("Kiwify", productId);

            Assert.NotNull(map);
            Assert.Equal(expectedPlan, map!.PlanType);
            Assert.Equal(expectedMonths, map.PeriodMonths);
            Assert.Equal(expectedQuota, map.QuotaDocuments);
            var roles = map.GetRoles();
            Assert.Contains("AutonomousProfessional", roles);
            Assert.Contains("Teacher", roles);
        }

        [Theory]
        [InlineData("PROD-STD-ANUAL", 12, PlanType.Standard)]
        [InlineData("PROD-GLD-TRI", 3, PlanType.Golden)]
        public async Task Order_approved_for_cycle_product_sets_end_date_by_period(string productId, int months, PlanType plan)
        {
            using var h = CreateHarness();
            var before = DateTime.UtcNow;

            await SendAndDrainAsync(h, "order_approved", $"ord-{productId}", $"{productId.ToLowerInvariant()}@exemplo.com", productId);

            var sub = h.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.Equal(plan, sub.PlanType);
            Assert.Equal(SubscriptionStatus.Active, sub.Status);
            AssertApprox(before.AddMonths(months), sub.EndDate);
        }

        [Fact]
        public async Task Subscription_renewed_for_annual_product_extends_twelve_months()
        {
            using var h = CreateHarness();
            const string email = "renova.anual@exemplo.com";
            const string orderId = "ord-std-anual-1";

            await SendAndDrainAsync(h, "order_approved", orderId, email, "PROD-STD-ANUAL");

            var sub = h.Db.PlanSubscriptions.Single();
            sub.Status = SubscriptionStatus.PastDue;
            sub.StartDate = DateTime.UtcNow.AddMonths(-12).AddDays(-2);
            sub.EndDate = DateTime.UtcNow.AddDays(-2);
            h.Db.SaveChanges();

            var before = DateTime.UtcNow;
            await SendAndDrainAsync(h, "subscription_renewed", orderId, email, "PROD-STD-ANUAL");

            var renewed = h.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.Equal(SubscriptionStatus.Active, renewed.Status);
            AssertApprox(before.AddMonths(12), renewed.EndDate);
        }

        [Fact]
        public async Task Subscription_renewed_without_product_keeps_previous_annual_period()
        {
            using var h = CreateHarness();
            const string email = "renova.semproduto@exemplo.com";
            const string orderId = "ord-std-anual-2";

            await SendAndDrainAsync(h, "order_approved", orderId, email, "PROD-STD-ANUAL");

            var before = DateTime.UtcNow;
            await h.SendSignedWebhookAsync(new
            {
                order_id = orderId,
                webhook_event_type = "subscription_renewed",
                order_status = "paid",
                Customer = new { email, full_name = "Cliente Ciclo" }
            });
            await h.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            var renewed = h.Db.PlanSubscriptions.AsNoTracking().Single();
            AssertApprox(before.AddMonths(12), renewed.EndDate);
        }

        [Fact]
        public async Task Upgrade_standard_monthly_to_golden_annual_same_email_ends_golden_twelve_months()
        {
            using var h = CreateHarness();
            const string email = "upgrade.ciclo@exemplo.com";

            await SendAndDrainAsync(h, "order_approved", "ord-std-mensal", email, "PROD-STD-MENSAL");
            var first = h.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.Equal(PlanType.Standard, first.PlanType);

            // Golden anual: o JSON de teste só tem Golden trimestral; adiciona o Golden anual no banco
            // para cobrir também o mapeamento vindo da tabela CheckoutProductPlanMaps.
            h.Db.CheckoutProductPlanMaps.Add(new SingularSystem.Models.Entities.CheckoutProductPlanMap
            {
                Id = Guid.NewGuid(),
                Gateway = "Kiwify",
                ProductId = "PROD-GLD-ANUAL",
                PlanType = PlanType.Golden,
                QuotaDocuments = 0,
                DefaultMaxUsers = 0,
                Role = "AutonomousProfessional,Teacher",
                PeriodMonths = 12
            });
            h.Db.SaveChanges();

            var before = DateTime.UtcNow;
            await SendAndDrainAsync(h, "order_approved", "ord-gld-anual", email, "PROD-GLD-ANUAL");

            Assert.Equal(1, h.Db.Users.AsNoTracking().Count());
            var upgraded = h.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.Equal(PlanType.Golden, upgraded.PlanType);
            Assert.Equal(SubscriptionStatus.Active, upgraded.Status);
            AssertApprox(before.AddMonths(12), upgraded.EndDate);
        }

        [Fact]
        public async Task Expiration_service_does_not_mark_annual_subscription_past_due_before_twelve_months()
        {
            using var h = CreateHarness();
            await SendAndDrainAsync(h, "order_approved", "ord-exp-anual", "exp.anual@exemplo.com", "PROD-STD-ANUAL");

            var service = new SubscriptionExpirationService(null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<SubscriptionExpirationService>.Instance);
            var start = h.Db.PlanSubscriptions.AsNoTracking().Single().StartDate;

            var (expired11, _) = await service.ProcessExpirationsCoreAsync(h.Db, start.AddMonths(11).AddDays(29));
            Assert.Equal(0, expired11);
            Assert.Equal(SubscriptionStatus.Active, h.Db.PlanSubscriptions.AsNoTracking().Single().Status);

            var (expired12, _) = await service.ProcessExpirationsCoreAsync(h.Db, start.AddMonths(12).AddDays(1));
            Assert.Equal(1, expired12);
        }

        [Theory]
        [InlineData(30, 1)]
        [InlineData(7, 1)]
        [InlineData(91, 3)]
        [InlineData(365, 12)]
        [InlineData(366, 12)]
        public void InferPreviousPeriodMonths_rounds_to_cycle(int days, int expectedMonths)
        {
            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var sub = new PlanSubscription { StartDate = start, EndDate = start.AddDays(days) };
            Assert.Equal(expectedMonths, SubscriptionTransitionService.InferPreviousPeriodMonths(sub));
        }
    }
}
