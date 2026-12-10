using System;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Authorization;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    public sealed class SubscriptionTransitionPropertyTests
    {
        public sealed record SuspensionCase(int Seed, string EventType, bool StartPastDue, bool HasExistingSubscription, int StudentCount);

        public static class SuspensionCaseArb
        {
            public static Arbitrary<SuspensionCase> Arbitrary()
            {
                return (from seed in Gen.Choose(1, 100000)
                        from evType in Gen.Elements("order_refunded", "chargeback", "subscription_canceled")
                        from pastDue in Arb.Generate<bool>()
                        from hasSub in Arb.Generate<bool>()
                        from students in Gen.Choose(1, 5)
                        select new SuspensionCase(seed, evType, pastDue, hasSub, students)).ToArbitrary();
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 13: Suspensão transita e preserva dados
        // Validates: Requirements 6.1, 6.2, 6.3, 6.4
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(SuspensionCaseArb) })]
        public Property Suspension_transitions_to_suspended_preserves_all_tenant_data_and_handles_missing_subscription(SuspensionCase c)
        {
            using var harness = new CheckoutTestHarness();
            var orderId = $"ord-susp-{c.Seed}";
            var email = $"susp{c.Seed}@exemplo.com";

            if (!c.HasExistingSubscription)
            {
                var resp = harness.SendSignedWebhookAsync(new
                {
                    order_id = orderId,
                    webhook_event_type = c.EventType,
                    order_status = "refunded",
                    Customer = new { email, full_name = "Sem Conta" }
                }).GetAwaiter().GetResult();

                harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true).GetAwaiter().GetResult();

                var is200 = resp is Microsoft.AspNetCore.Mvc.OkObjectResult;
                var zeroSubs = harness.Db.PlanSubscriptions.AsNoTracking().Count() == 0;
                var zeroUsers = harness.Db.Users.AsNoTracking().Count() == 0;
                var zeroEmails = harness.EmailService.SentEmails.Count == 0;
                var audited = harness.Db.CheckoutAuditEvents.AsNoTracking().Count() == 1;

                return (is200 && zeroSubs && zeroUsers && zeroEmails && audited)
                    .ToProperty()
                    .Label($"Missing sub case: 200={is200}, subs={harness.Db.PlanSubscriptions.Count()}, emails={harness.EmailService.SentEmails.Count}");
            }

            // Provisiona conta + assinatura primeiro
            harness.SendSignedWebhookAsync(new
            {
                order_id = orderId,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = "Mariana Dias" },
                Product = new { product_id = "kiwify-plan-golden" }
            }).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false).GetAwaiter().GetResult();

            var sub = harness.Db.PlanSubscriptions.Single();
            var tenantId = sub.TenantId;
            if (c.StartPastDue)
            {
                sub.Status = SubscriptionStatus.PastDue;
            }

            // Cria alunos pertencentes ao tenant para provar preservação integral de dados (Req 6.2)
            for (var i = 0; i < c.StudentCount; i++)
            {
                harness.Db.Students.Add(new Student
                {
                    ID = Guid.NewGuid(),
                    FullName = $"Aluno Preservado {i}",
                    DateOfBirth = new DateTime(2015, 1, 1),
                    Sex = Sex.Male,
                    TenantId = tenantId,
                    IsActive = true,
                    City = "",
                    State = "",
                    Address = "",
                    NameOfPersonResponsible = "Responsavel Teste"
                });
            }
            harness.Db.SaveChanges();

            // Envia evento de estorno / chargeback / cancelamento
            var suspResp = harness.SendSignedWebhookAsync(new
            {
                order_id = orderId,
                webhook_event_type = c.EventType,
                order_status = "refunded",
                Customer = new { email, full_name = "Mariana Dias" }
            }).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false).GetAwaiter().GetResult();

            var updatedSub = harness.Db.PlanSubscriptions.AsNoTracking().Single();
            var preservedStudents = harness.Db.Students.AsNoTracking().Count(s => s.TenantId == tenantId);
            var suspensionEmailEnqueued = harness.Scheduler.EnqueuedEmails.Any(e => e.EmailType == CheckoutEmailType.Suspension);

            // Verifica integração com trava M3 existente (sem reimplementar — SubscriptionSuspended bloqueia escrita)
            var postDenial = SubscriptionStatusRules.EvaluateDetailed(updatedSub.Status, "POST");
            var postBlocked = postDenial is not null && postDenial.ErrorCode == SingularSystem.Domain.Plans.PlanErrorCodes.SubscriptionSuspended;

            return (suspResp is Microsoft.AspNetCore.Mvc.OkObjectResult
                && updatedSub.Status == SubscriptionStatus.Suspended
                && preservedStudents == c.StudentCount
                && suspensionEmailEnqueued
                && postBlocked)
                .ToProperty()
                .Label($"status={updatedSub.Status}, students={preservedStudents}/{c.StudentCount}, email={suspensionEmailEnqueued}, postBlocked={postBlocked}");
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 14: Renovação recalcula datas e reativa
        // Validates: Requirements 1.3
        [Property(MaxTest = 100)]
        public Property Renewal_recalculates_end_date_by_period_months_and_reactivates_past_due_subscription(PositiveInt seed)
        {
            var periodMonths = 1 + (seed.Get % 12); // P entre 1 e 12 meses
            using var harness = new CheckoutTestHarness();

            var productId = $"kiwify-renew-p{periodMonths}";
            harness.Db.CheckoutProductPlanMaps.Add(new CheckoutProductPlanMap
            {
                Id = Guid.NewGuid(),
                Gateway = "Kiwify",
                ProductId = productId,
                PlanType = PlanType.Golden,
                QuotaDocuments = 0,
                DefaultMaxUsers = 0,
                Role = "AutonomousProfessional",
                PeriodMonths = periodMonths
            });
            harness.Db.SaveChanges();

            var orderId = $"ord-ren-{seed.Get}";
            var email = $"ren{seed.Get}@exemplo.com";

            harness.SendSignedWebhookAsync(new
            {
                order_id = orderId,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = "Renato Silva" },
                Product = new { product_id = productId }
            }).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false).GetAwaiter().GetResult();

            // Coloca assinatura em PastDue (simulando SubscriptionExpirationService do M3)
            var sub = harness.Db.PlanSubscriptions.Single();
            sub.Status = SubscriptionStatus.PastDue;
            sub.StartDate = DateTime.UtcNow.AddDays(-40);
            sub.EndDate = DateTime.UtcNow.AddDays(-10);
            harness.Db.SaveChanges();

            // Recebe subscription_renewed
            harness.SendSignedWebhookAsync(new
            {
                order_id = orderId,
                webhook_event_type = "subscription_renewed",
                order_status = "paid",
                Customer = new { email, full_name = "Renato Silva" },
                Product = new { product_id = productId }
            }).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false).GetAwaiter().GetResult();

            var renewed = harness.Db.PlanSubscriptions.AsNoTracking().Single();
            var expectedEndDate = renewed.StartDate.AddMonths(periodMonths);

            var ok = renewed.Status == SubscriptionStatus.Active
                && renewed.EndDate.HasValue
                && Math.Abs((renewed.EndDate.Value - expectedEndDate).TotalSeconds) < 2;

            return ok.ToProperty()
                .Label($"P={periodMonths}, status={renewed.Status}, start={renewed.StartDate:O}, end={renewed.EndDate:O}, expected={expectedEndDate:O}");
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 15: Round-trip suspender → recomprar → reativar
        // Validates: Requirements 6.6
        [Property(MaxTest = 100)]
        public Property Roundtrip_suspend_then_repurchase_reactivates_same_subscription_without_duplicating_account(PositiveInt seed)
        {
            using var harness = new CheckoutTestHarness();
            var email = $"roundtrip{seed.Get}@exemplo.com";
            var order1 = $"ord-rt1-{seed.Get}";
            var order2 = $"ord-rt2-{seed.Get}";

            // 1. Compra inicial (Standard)
            harness.SendSignedWebhookAsync(new
            {
                order_id = order1,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = "Juliana Melo" },
                Product = new { product_id = "kiwify-plan-standard" }
            }).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false).GetAwaiter().GetResult();

            var originalUserId = harness.Db.Users.AsNoTracking().Single().Id;
            var originalSubId = harness.Db.PlanSubscriptions.AsNoTracking().Single().ID;

            // 2. Estorno → Suspended
            harness.SendSignedWebhookAsync(new
            {
                order_id = order1,
                webhook_event_type = "order_refunded",
                order_status = "refunded",
                Customer = new { email, full_name = "Juliana Melo" }
            }).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false).GetAwaiter().GetResult();

            var suspendedSub = harness.Db.PlanSubscriptions.AsNoTracking().Single();
            if (suspendedSub.Status != SubscriptionStatus.Suspended)
            {
                return false.ToProperty().Label("Expected Suspended after refund.");
            }

            // 3. Nova compra (Golden) → Fluxo 2 reativa a MESMA assinatura
            harness.SendSignedWebhookAsync(new
            {
                order_id = order2,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = "Juliana Melo" },
                Product = new { product_id = "kiwify-plan-golden" }
            }).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false).GetAwaiter().GetResult();

            var usersCount = harness.Db.Users.AsNoTracking().Count();
            var subsCount = harness.Db.PlanSubscriptions.AsNoTracking().Count();
            var finalSub = harness.Db.PlanSubscriptions.AsNoTracking().Single();
            var reactivationEmailEnqueued = harness.Scheduler.EnqueuedEmails.Any(e => e.EmailType == CheckoutEmailType.Reactivation);

            var ok = usersCount == 1
                && subsCount == 1
                && harness.Db.Users.AsNoTracking().Single().Id == originalUserId
                && finalSub.ID == originalSubId
                && finalSub.Status == SubscriptionStatus.Active
                && finalSub.PlanType == PlanType.Golden
                && finalSub.QuotaDocuments == 0
                && finalSub.ExternalPaymentId == order2
                && reactivationEmailEnqueued;

            return ok.ToProperty()
                .Label($"users={usersCount}, subs={subsCount}, sameSub={finalSub.ID == originalSubId}, status={finalSub.Status}, reactEmail={reactivationEmailEnqueued}");
        }
    }
}
