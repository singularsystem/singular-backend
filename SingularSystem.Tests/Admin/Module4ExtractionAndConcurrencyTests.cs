using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.Admin
{
    public sealed class Module4ExtractionAndConcurrencyTests
    {
        [Theory]
        [InlineData("kiwify-plan-standard", PlanType.Standard, 5, 0, new[] { "AutonomousProfessional", "Teacher" })]
        [InlineData("kiwify-plan-golden", PlanType.Golden, 0, 0, new[] { "AutonomousProfessional", "Teacher" })]
        [InlineData("kiwify-plan-empresa", PlanType.Empresa, 0, 5, new[] { "SchoolAdmin" })]
        public async Task ProvisioningService_after_extraction_matches_expected_flow1_and_flow2_results(
            string productId,
            PlanType expectedPlan,
            int expectedQuota,
            int expectedMaxUsers,
            string[] expectedRoles)
        {
            using var harness = new CheckoutTestHarness();

            var ev1 = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = $"ord-ext-{Guid.NewGuid():N}",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = $"buyer-{Guid.NewGuid():N}@exemplo.com",
                BuyerName = "Comprador Teste",
                ProductId = productId
            };

            var res1 = await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(ev1);
            await harness.Db.SaveChangesAsync();

            Assert.True(res1.IsNewUser);
            Assert.Equal(expectedPlan.ToString(), res1.PlanName);
            Assert.Equal(expectedQuota, res1.QuotaDocuments);
            Assert.Equal(expectedMaxUsers, res1.MaxUsers);

            var user = await harness.UserManager.FindByIdAsync(res1.UserId);
            Assert.NotNull(user);
            var actualRoles = (await harness.UserManager.GetRolesAsync(user!)).OrderBy(r => r).ToArray();
            Assert.Equal(expectedRoles.OrderBy(r => r).ToArray(), actualRoles);

            // Flow 2: upgrade to Empresa when currently Standard/Golden, or Golden when currently Empresa
            var upgradeProduct = expectedPlan == PlanType.Empresa ? "kiwify-plan-golden" : "kiwify-plan-empresa";
            var upgradeExpectedRoles = expectedPlan == PlanType.Empresa
                ? new[] { "AutonomousProfessional", "Teacher" }
                : new[] { "SchoolAdmin" };

            var ev2 = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = $"ord-upg-{Guid.NewGuid():N}",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = ev1.BuyerEmail,
                BuyerName = ev1.BuyerName,
                ProductId = upgradeProduct
            };

            var res2 = await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(ev2);
            await harness.Db.SaveChangesAsync();

            Assert.False(res2.IsNewUser);
            var upgradedRoles = (await harness.UserManager.GetRolesAsync(user!)).OrderBy(r => r).ToArray();
            Assert.Equal(upgradeExpectedRoles.OrderBy(r => r).ToArray(), upgradedRoles);
        }

        [Fact]
        public async Task SubscriptionTransitionService_after_extraction_preserves_webhook_transitions()
        {
            using var harness = new CheckoutTestHarness();

            var evBuy = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-trans-1",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = "trans@exemplo.com",
                BuyerName = "Trans Teste",
                ProductId = "kiwify-plan-standard"
            };
            var prov = await harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(evBuy);
            await harness.Db.SaveChangesAsync();

            // Active -> PastDue (subscription_late)
            var lateRes = await harness.TransitionService.MarkPastDueInTransactionAsync(new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-trans-1",
                EventType = CheckoutEventType.SubscriptionLate,
                BuyerEmail = "trans@exemplo.com"
            });
            await harness.Db.SaveChangesAsync();
            Assert.True(lateRes.SubscriptionMatched);
            Assert.Equal(SubscriptionStatus.PastDue, (await harness.Db.PlanSubscriptions.FirstAsync(s => s.TenantId == prov.TenantId)).Status);

            // PastDue -> Active (renew)
            var renewRes = await harness.TransitionService.RenewSubscriptionInTransactionAsync(new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-trans-1",
                EventType = CheckoutEventType.SubscriptionRenewed,
                BuyerEmail = "trans@exemplo.com",
                ProductId = "kiwify-plan-standard"
            });
            await harness.Db.SaveChangesAsync();
            Assert.True(renewRes.SubscriptionMatched);
            Assert.Equal(SubscriptionStatus.Active, (await harness.Db.PlanSubscriptions.FirstAsync(s => s.TenantId == prov.TenantId)).Status);

            // Active -> Suspended (refund)
            var suspRes = await harness.TransitionService.SuspendSubscriptionInTransactionAsync(new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-trans-1",
                EventType = CheckoutEventType.OrderRefunded,
                BuyerEmail = "trans@exemplo.com"
            });
            await harness.Db.SaveChangesAsync();
            Assert.True(suspRes.SubscriptionMatched);
            Assert.Equal(SubscriptionStatus.Suspended, (await harness.Db.PlanSubscriptions.FirstAsync(s => s.TenantId == prov.TenantId)).Status);
        }

        [Fact]
        public async Task ProcessCheckoutEventJob_retries_when_panel_updates_subscription_concurrently_during_webhook_suspend()
        {
            using var harness = new CheckoutTestHarness(useTempFileSqlite: true);

            // 1. Seed initial approved purchase
            await harness.SendSignedWebhookAsync(new
            {
                order_id = "ord-conc-1",
                order_status = "paid",
                webhook_event_type = "order_approved",
                Product = new { product_id = "kiwify-plan-standard" },
                Customer = new { email = "conc@exemplo.com", full_name = "Concorrencia Teste" }
            });
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            var subBefore = await harness.Db.PlanSubscriptions.AsNoTracking().SingleAsync();
            Assert.Equal(SubscriptionStatus.Active, subBefore.Status);

            // 2. Simulate two AppDbContext instances concurrently reading and modifying the same PlanSubscription on SQLite:
            //    panelCtx commits QuotaDocuments = 15; webhookCtx (stale) hits DbUpdateConcurrencyException on SaveChanges.
            var options2 = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(harness.ConnectionString).Options;
            await using (var webhookCtx = new AppDbContext(options2))
            await using (var panelCtx = new AppDbContext(options2))
            {
                var subWebhook = await webhookCtx.PlanSubscriptions.SingleAsync(s => s.ID == subBefore.ID);
                var subPanel = await panelCtx.PlanSubscriptions.SingleAsync(s => s.ID == subBefore.ID);

                subPanel.QuotaDocuments = 15;
                subPanel.UpdatedAt = DateTime.UtcNow;
                await panelCtx.SaveChangesAsync();

                subWebhook.Status = SubscriptionStatus.Suspended;
                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => webhookCtx.SaveChangesAsync());
            }

            // 3. Simulate DbUpdateConcurrencyException inside ProcessCheckoutEventJob on attempt 1 (rotating ConcurrencyStamp
            //    before SaveChanges), verifying ProcessJob rolls back, retries on attempt 2, and persists Suspended.
            var simulatedConflictCount = 0;
            harness.ProcessJob.BeforeCommitTestHook = async ev =>
            {
                if (ev.EventType == CheckoutEventType.OrderRefunded &&
                    Interlocked.Increment(ref simulatedConflictCount) == 1)
                {
                    await harness.Db.Database.ExecuteSqlRawAsync(
                        "UPDATE PlanSubscriptions SET ConcurrencyStamp = {0} WHERE ID = {1}",
                        Guid.NewGuid(),
                        subBefore.ID);
                }
            };

            // 4. Fire refund webhook -> triggers SuspendSubscriptionInTransactionAsync + concurrency retry
            await harness.SendSignedWebhookAsync(new
            {
                order_id = "ord-conc-1",
                order_status = "refunded",
                webhook_event_type = "order_refunded",
                Product = new { product_id = "kiwify-plan-standard" },
                Customer = new { email = "conc@exemplo.com", full_name = "Concorrencia Teste" }
            });
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            Assert.Equal(2, simulatedConflictCount); // 1ª tentativa com conflito + 2ª tentativa com sucesso

            // 5. Verify both the panel's quota change and the webhook's suspension persisted cleanly after retry
            harness.Db.ChangeTracker.Clear();
            var finalSub = await harness.Db.PlanSubscriptions.AsNoTracking().SingleAsync(s => s.ID == subBefore.ID);
            Assert.Equal(SubscriptionStatus.Suspended, finalSub.Status);
            Assert.Equal(15, finalSub.QuotaDocuments);
        }

        [Fact]
        public async Task SubscriptionExpirationService_retries_on_concurrency_conflict_and_completes()
        {
            using var harness = new CheckoutTestHarness(useTempFileSqlite: true);

            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = "tenant-exp-conc",
                PlanType = PlanType.Standard,
                Status = SubscriptionStatus.Active,
                QuotaDocuments = 5,
                MaxUsers = 0,
                StartDate = DateTime.UtcNow.AddDays(-40),
                EndDate = DateTime.UtcNow.AddDays(-1),
                CreatedAt = DateTime.UtcNow.AddDays(-40)
            };
            harness.Db.PlanSubscriptions.Add(sub);
            await harness.Db.SaveChangesAsync();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(opt => opt.UseSqlite(harness.ConnectionString));
            using var sp = services.BuildServiceProvider();

            var expService = new SubscriptionExpirationService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                new CapturingLogger<SubscriptionExpirationService>());

            // Load via ctx1, simulate concurrent modification via ctx2, then run ProcessExpirationsCoreAsync
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(harness.ConnectionString).Options;
            await using var ctx1 = new AppDbContext(options);

            // Pre-load expired sub in ctx1 with stale ConcurrencyStamp before modifying in ctx2
            var tracked = await ctx1.PlanSubscriptions.SingleAsync(s => s.ID == sub.ID);
            await using (var ctx2 = new AppDbContext(options))
            {
                var other = await ctx2.PlanSubscriptions.SingleAsync(s => s.ID == sub.ID);
                other.QuotaDocuments = 12;
                await ctx2.SaveChangesAsync();
            }

            // Force tracked entity in ctx1 to trigger DbUpdateConcurrencyException on first SaveChangesAsync
            tracked.Status = SubscriptionStatus.PastDue;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => ctx1.SaveChangesAsync());
            ctx1.ChangeTracker.Clear();

            var (expired, suspended) = await expService.ProcessExpirationsCoreAsync(ctx1, DateTime.UtcNow);
            Assert.Equal(1, expired);
            Assert.Equal(0, suspended);

            var updated = await ctx1.PlanSubscriptions.AsNoTracking().SingleAsync(s => s.ID == sub.ID);
            Assert.Equal(SubscriptionStatus.PastDue, updated.Status);
            Assert.Equal(12, updated.QuotaDocuments);
        }
    }
}
