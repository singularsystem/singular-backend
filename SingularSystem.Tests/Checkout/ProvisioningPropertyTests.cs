using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    public sealed class ProvisioningPropertyTests
    {
        public sealed record Flow1Case(int Seed, string ProductId, int EmpresaMaxUsers);

        public static class Flow1CaseArb
        {
            public static Arbitrary<Flow1Case> Arbitrary()
            {
                return (from seed in Gen.Choose(1, 100000)
                        from prod in Gen.Elements("kiwify-plan-standard", "kiwify-plan-golden", "kiwify-plan-empresa")
                        from maxUsers in Gen.Choose(2, 50)
                        select new Flow1Case(seed, prod, maxUsers)).ToArbitrary();
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 10: Fluxo 1 cria exatamente o estado mapeado
        // Validates: Requirements 4.1, 4.7, 4.9, 4.10
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(Flow1CaseArb) })]
        public Property Flow1_creates_exact_mapped_user_role_tenant_and_subscription_without_issuer_profile(Flow1Case c)
        {
            using var harness = new CheckoutTestHarness();

            var orderId = $"ord-f1-{c.Seed}";
            var email = $"novo{c.Seed}@exemplo.com";
            var payload = new
            {
                order_id = orderId,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = "Fernanda Alves" },
                Product = new
                {
                    product_id = c.ProductId,
                    max_users = c.ProductId == "kiwify-plan-empresa" ? (int?)c.EmpresaMaxUsers : null
                }
            };

            harness.SendSignedWebhookAsync(payload).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false).GetAwaiter().GetResult();

            var users = harness.Db.Users.AsNoTracking().ToList();
            var subs = harness.Db.PlanSubscriptions.AsNoTracking().ToList();
            var profiles = harness.Db.IssuerProfiles.AsNoTracking().ToList();

            if (users.Count != 1 || subs.Count != 1 || profiles.Count != 0)
            {
                return false.ToProperty().Label($"users={users.Count}, subs={subs.Count}, profiles={profiles.Count}");
            }

            var user = users[0];
            var sub = subs[0];
            var trackedUser = harness.UserManager.FindByIdAsync(user.Id).GetAwaiter().GetResult()!;
            var roles = harness.UserManager.GetRolesAsync(trackedUser).GetAwaiter().GetResult();

            var expectedPlan = c.ProductId switch
            {
                "kiwify-plan-standard" => PlanType.Standard,
                "kiwify-plan-golden" => PlanType.Golden,
                _ => PlanType.Empresa
            };
            var expectedQuota = expectedPlan == PlanType.Standard ? 5 : 0;
            var expectedRoles = expectedPlan == PlanType.Empresa
                ? new[] { "SchoolAdmin" }
                : new[] { "AutonomousProfessional", "Teacher" };
            var expectedMaxUsers = expectedPlan == PlanType.Empresa ? c.EmpresaMaxUsers : 0;

            var rolesMatch = expectedRoles.All(r => roles.Contains(r)) && roles.Count == expectedRoles.Length;

            var ok = string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase)
                && user.MustChangePassword
                && string.IsNullOrEmpty(user.PasswordHash)
                && user.TenantId == user.Id
                && rolesMatch
                && sub.TenantId == user.Id
                && sub.Status == SubscriptionStatus.Active
                && sub.PlanType == expectedPlan
                && sub.QuotaDocuments == expectedQuota
                && sub.MaxUsers == expectedMaxUsers
                && sub.ExternalPaymentId == orderId
                && sub.EndDate.HasValue
                && sub.EndDate.Value > sub.StartDate;

            return ok.ToProperty()
                .Label($"Plan={expectedPlan}, Role={string.Join(",", roles)}, Quota={sub.QuotaDocuments}, MaxUsers={sub.MaxUsers}/{expectedMaxUsers}");
        }

        public sealed record Flow2Case(int Seed, string InitialProduct, string UpgradeProduct, int EmpresaMaxUsers, bool StartSuspended);

        public static class Flow2CaseArb
        {
            public static Arbitrary<Flow2Case> Arbitrary()
            {
                var prods = new[] { "kiwify-plan-standard", "kiwify-plan-golden", "kiwify-plan-empresa" };
                return (from seed in Gen.Choose(1, 100000)
                        from p1 in Gen.Elements(prods)
                        from p2 in Gen.Elements(prods)
                        from maxU in Gen.Choose(3, 30)
                        from susp in Arb.Generate<bool>()
                        select new Flow2Case(seed, p1, p2, maxU, susp)).ToArbitrary();
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 11: Fluxo 2 atualiza sem duplicar
        // Validates: Requirements 4.3, 6.6
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(Flow2CaseArb) })]
        public Property Flow2_updates_existing_subscription_and_role_without_duplicating_user_or_subscription(Flow2Case c)
        {
            using var harness = new CheckoutTestHarness();
            var email = $"upgrade{c.Seed}@exemplo.com";

            // 1. Compra inicial (Fluxo 1)
            harness.SendSignedWebhookAsync(new
            {
                order_id = $"ord-init-{c.Seed}",
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = "Ricardo Mendes" },
                Product = new { product_id = c.InitialProduct, max_users = 5 }
            }).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false).GetAwaiter().GetResult();

            if (c.StartSuspended)
            {
                var subToSuspend = harness.Db.PlanSubscriptions.Single();
                subToSuspend.Status = SubscriptionStatus.Suspended;
                harness.Db.SaveChanges();
            }

            var initialUserId = harness.Db.Users.AsNoTracking().Single().Id;
            var initialSubId = harness.Db.PlanSubscriptions.AsNoTracking().Single().ID;

            // 2. Compra subsequente com mesmo e-mail em caixa diferente (normalização) -> Fluxo 2
            var upgradeOrderId = $"ord-upg-{c.Seed}";
            harness.SendSignedWebhookAsync(new
            {
                order_id = upgradeOrderId,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email = email.ToUpperInvariant(), full_name = "Ricardo Mendes" },
                Product = new
                {
                    product_id = c.UpgradeProduct,
                    max_users = c.UpgradeProduct == "kiwify-plan-empresa" ? (int?)c.EmpresaMaxUsers : null
                }
            }).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false).GetAwaiter().GetResult();

            var users = harness.Db.Users.AsNoTracking().ToList();
            var subs = harness.Db.PlanSubscriptions.AsNoTracking().ToList();
            if (users.Count != 1 || subs.Count != 1)
            {
                return false.ToProperty().Label($"Duplicated records! users={users.Count}, subs={subs.Count}");
            }

            var sub = subs[0];
            var trackedUser = harness.UserManager.FindByIdAsync(initialUserId).GetAwaiter().GetResult()!;
            var roles = harness.UserManager.GetRolesAsync(trackedUser).GetAwaiter().GetResult();

            var expectedPlan = c.UpgradeProduct switch
            {
                "kiwify-plan-standard" => PlanType.Standard,
                "kiwify-plan-golden" => PlanType.Golden,
                _ => PlanType.Empresa
            };
            var expectedRoles = expectedPlan == PlanType.Empresa
                ? new[] { "SchoolAdmin" }
                : new[] { "AutonomousProfessional", "Teacher" };
            var expectedQuota = expectedPlan == PlanType.Standard ? 5 : 0;
            var expectedMaxUsers = expectedPlan == PlanType.Empresa ? c.EmpresaMaxUsers : 0;

            var ok = users[0].Id == initialUserId
                && sub.ID == initialSubId
                && sub.Status == SubscriptionStatus.Active
                && sub.PlanType == expectedPlan
                && sub.QuotaDocuments == expectedQuota
                && sub.MaxUsers == expectedMaxUsers
                && sub.ExternalPaymentId == upgradeOrderId
                && expectedRoles.All(r => roles.Contains(r))
                && roles.Count == expectedRoles.Length;

            return ok.ToProperty()
                .Label($"subIdMatch={sub.ID == initialSubId}, status={sub.Status}, plan={sub.PlanType}/{expectedPlan}, roles={string.Join(",", roles)}");
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 12: Token/e-mail apenas pós-commit
        // Validates: Requirements 4.2, 5.1, 5.2
        [Property(MaxTest = 100)]
        public Property First_access_token_and_email_are_only_created_when_transaction_commits(PositiveInt seed, bool failBeforeCommit)
        {
            using var harness = new CheckoutTestHarness();

            harness.SendSignedWebhookAsync(new
            {
                order_id = $"ord-postcommit-{seed.Get}",
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email = $"post{seed.Get}@exemplo.com", full_name = "Lucia Castro" },
                Product = new { product_id = "kiwify-plan-standard" }
            }).GetAwaiter().GetResult();

            var jobItem = harness.Scheduler.EnqueuedEvents[0];

            if (failBeforeCommit)
            {
                harness.ProcessJob.BeforeCommitTestHook = _ => throw new IOException("Forced rollback before commit");
                try
                {
                    harness.ProcessJob.ExecuteAsync(jobItem.AuditEventId, jobItem.JobId).GetAwaiter().GetResult();
                }
                catch (IOException) { }

                var noEmails = harness.Scheduler.EnqueuedEmails.Count == 0;
                var noUsers = harness.Db.Users.AsNoTracking().Count() == 0;
                return (noEmails && noUsers).ToProperty().Label($"Expected no email/user on rollback: emails={harness.Scheduler.EnqueuedEmails.Count}");
            }
            else
            {
                harness.ProcessJob.ExecuteAsync(jobItem.AuditEventId, jobItem.JobId).GetAwaiter().GetResult();

                var oneWelcomeEmail = harness.Scheduler.EnqueuedEmails.Count == 1
                    && harness.Scheduler.EnqueuedEmails[0].EmailType == CheckoutEmailType.Welcome
                    && !string.IsNullOrWhiteSpace(harness.Scheduler.EnqueuedEmails[0].FirstAccessToken);
                var oneUser = harness.Db.Users.AsNoTracking().Count() == 1;

                return (oneWelcomeEmail && oneUser).ToProperty().Label($"Expected 1 welcome email with token after commit.");
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 23: Produto sem mapeamento é falha não-transitória
        // Validates: Requirements 4.9, 9.3
        [Property(MaxTest = 100)]
        public Property Unmapped_product_causes_immediate_non_transient_terminal_failure_with_zero_retries(PositiveInt seed)
        {
            using var harness = new CheckoutTestHarness();
            var orderId = $"ord-unmapped-{seed.Get}";
            var unmappedProductId = $"unknown-product-{seed.Get}";

            harness.SendSignedWebhookAsync(new
            {
                order_id = orderId,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email = $"unmap{seed.Get}@exemplo.com", full_name = "Pedro Costa" },
                Product = new { product_id = unmappedProductId }
            }).GetAwaiter().GetResult();

            var jobItem = harness.Scheduler.EnqueuedEvents[0];

            // Não deve lançar exceção para o Hangfire (zero retries!)
            var threwForRetry = false;
            try
            {
                harness.ProcessJob.ExecuteAsync(jobItem.AuditEventId, jobItem.JobId).GetAwaiter().GetResult();
            }
            catch
            {
                threwForRetry = true;
            }

            var noUsers = harness.Db.Users.AsNoTracking().Count() == 0;
            var noSubs = harness.Db.PlanSubscriptions.AsNoTracking().Count() == 0;
            var noProcessed = harness.Db.ProcessedCheckoutEvents.AsNoTracking().Count() == 0;
            var noEmails = harness.Scheduler.EnqueuedEmails.Count == 0;
            var terminalFailureLogged = harness.Db.Logs.AsNoTracking().Any(l =>
                l.EntityType == CheckoutAuditTrailService.CategoryJobTerminalFailure &&
                l.Message.Contains(orderId));
            var internalAlertEnqueued = harness.Scheduler.EnqueuedAlerts.Any(a => a.OrderId == orderId);

            return (!threwForRetry && noUsers && noSubs && noProcessed && noEmails && terminalFailureLogged && internalAlertEnqueued)
                .ToProperty()
                .Label($"threw={threwForRetry}, users={harness.Db.Users.Count()}, terminalLog={terminalFailureLogged}, alert={internalAlertEnqueued}");
        }

        // Task 7.9: Smoke timing — transação de provisionamento completa em < 2s do início do job ao commit (Req 4.5, 7.4)
        [Fact]
        public async Task Provisioning_transaction_completes_well_under_2_seconds()
        {
            using var harness = new CheckoutTestHarness();

            await harness.SendSignedWebhookAsync(new
            {
                order_id = "ord-timing-001",
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email = "timing@exemplo.com", full_name = "Beatriz Timing" },
                Product = new { product_id = "kiwify-plan-golden" }
            });

            var item = Assert.Single(harness.Scheduler.EnqueuedEvents);

            var sw = Stopwatch.StartNew();
            await harness.ProcessJob.ExecuteAsync(item.AuditEventId, item.JobId, CancellationToken.None);
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 2000, $"Provisioning took {sw.ElapsedMilliseconds}ms, exceeding 2000ms SLA.");
            Assert.Equal(1, await harness.Db.Users.CountAsync());
            Assert.Equal(1, await harness.Db.PlanSubscriptions.CountAsync());
        }
    }
}
