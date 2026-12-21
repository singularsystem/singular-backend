using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Services.Antifraud;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class BlockedPurchaseReprocessPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 33: Reprocessamento após liberação provisiona uma única vez, recusa devolvida e é retentável sem duplicar
        // Validates: Requirements 9.4, 9.7, 9.8, 9.9, 9.10, 9.13
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ReprocessScenarioArb) })]
        public Property Reprocess_provisions_at_most_once_rejects_refunded_and_retries_without_duplication(ReprocessScenario scenario)
        {
            using var harness = new CheckoutTestHarness();
            var now = new DateTime(2026, 12, 10, 14, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
            var options = new CheckoutOptions
            {
                Kiwify = harness.Options.Kiwify,
                HashCpfSecret = "segredo-p33-teste",
                Retention = new CheckoutRetentionOptions { MonthsToExpire = 12 }
            };
            var monitor = new MutableOptionsMonitor<CheckoutOptions>(options);
            var hashService = new HashCpfService(monitor);
            var cpf = "321.654.987-00";
            var hashCpf = hashService.Compute(cpf).HashCpf!;

            // Histórico prévio de reembolso que originou os bloqueios
            var priorRefund = new RefundRecord
            {
                Id = Guid.NewGuid(),
                ExternalOrderId = "ord-p33-prior-refund",
                TenantId = "t-prior",
                HashCpf = hashCpf,
                Origin = RefundOrigin.Reembolso,
                OccurredAtUtc = now.AddDays(-10)
            };
            harness.Db.RefundRecords.Add(priorRefund);
            harness.Db.SaveChanges();

            // Helper para criar BlockedPurchase + CheckoutAuditEvent + ProcessedCheckoutEvent (BlockedNoProvisioning)
            BlockedPurchase SeedBlocked(string orderId, string email, DateTime blockedAt, bool refunded)
            {
                var raw = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    order_id = orderId,
                    webhook_event_type = "order_approved",
                    Customer = new { email, full_name = $"Cliente {orderId}", CPF = cpf },
                    Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
                }));

                var audit = harness.AuditTrail.RecordReceptionAsync(
                    "Kiwify", orderId, "order_approved", "198.51.100.1",
                    CheckoutAuditEvent.ResultAceito, raw, receivedAtUtc: blockedAt).GetAwaiter().GetResult();

                harness.Db.ProcessedCheckoutEvents.Add(new ProcessedCheckoutEvent
                {
                    Id = Guid.NewGuid(),
                    Gateway = "Kiwify",
                    ExternalOrderId = orderId,
                    EventType = CheckoutEventType.OrderApproved.ToString(),
                    ProcessedAtUtc = blockedAt,
                    ProvisionedUserId = ProcessCheckoutEventJob.BlockedNoProvisioningMarker,
                    HangfireJobId = $"job-{orderId}"
                });

                var blk = new BlockedPurchase
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = orderId,
                    HashCpf = hashCpf,
                    MatchedRefundRecordId = priorRefund.Id,
                    BlockedAtUtc = blockedAt,
                    RefundedAtUtc = refunded ? blockedAt.AddMinutes(5) : null,
                    ReleasedOrRefundedBy = refunded ? BlockedPurchaseReleaseHandler.SystemWebhookActor : null,
                    CheckoutAuditEventId = audit.Id,
                    UpdatedAtUtc = blockedAt
                };
                harness.Db.BlockedPurchases.Add(blk);
                harness.Db.SaveChanges();
                return blk;
            }

            var originOrderId = "ord-p33-origin";
            var origin = SeedBlocked(originOrderId, "origin@escola.edu.br", now.AddHours(-3), scenario.OriginRefunded);

            var siblingPending = scenario.HasSiblingPending
                ? SeedBlocked("ord-p33-sibling-pend", "sibling.pend@escola.edu.br", now.AddHours(-2), refunded: false)
                : null;

            var siblingRefunded = scenario.HasSiblingRefunded
                ? SeedBlocked("ord-p33-sibling-ref", "sibling.ref@escola.edu.br", now.AddHours(-1), refunded: true)
                : null;

            // Compra futura (BlockedAtUtc > GrantedAtUtc) NÃO deve ser provisionada pela liberação atual
            var futureBlocked = SeedBlocked("ord-p33-future", "future@escola.edu.br", now.AddHours(1), refunded: false);

            var reprocessor = new BlockedPurchaseReprocessor(
                harness.Db, harness.AuditTrail, harness.AdapterSelector, harness.ProvisioningService, timeProvider: clock);
            var releaseService = new BlockReleaseService(
                harness.Db, reprocessor, monitor, harness.Scheduler, harness.AuditTrail, timeProvider: clock);

            // Cenário de falha injetada no reprocessamento da origem
            if (!scenario.OriginRefunded && scenario.InjectFailureFirstAttempt)
            {
                reprocessor.OnBeforeCommitForTesting = b =>
                {
                    if (b.Id == origin.Id)
                    {
                        throw new InvalidOperationException("Falha simulada antes do commit no reprocessamento");
                    }
                };

                var failRes = releaseService.CreateAsync(originOrderId, "Motivo válido de liberação", "admin-1").GetAwaiter().GetResult();
                var grantPersisted = harness.Db.BlockReleaseGrants.AsNoTracking().Count() == 1;
                var zeroAccountsAfterFail = harness.Db.Users.AsNoTracking().Count() == 0
                    && harness.Db.PlanSubscriptions.AsNoTracking().Count() == 0;
                var originStillUnprovisioned = harness.Db.BlockedPurchases.AsNoTracking().Single(b => b.Id == origin.Id).ProvisionedAtUtc is null;
                var retryEnqueued = harness.Scheduler.EnqueuedBlockedReprocesses.Any(r => r.BlockedPurchaseId == origin.Id);
                var failureLogged = harness.Db.Logs.AsNoTracking().Any(l => l.EntityType == BlockedPurchaseReprocessor.CategoryBlockReleaseReprocessFailure);

                if (failRes.Status != BlockReleaseStatus.ReprocessFailed
                    || !grantPersisted || !zeroAccountsAfterFail || !originStillUnprovisioned || !retryEnqueued || !failureLogged)
                {
                    return false.ToProperty().Label(
                        $"InjectedFailure: status={failRes.Status}, grant={grantPersisted}, zeroAcc={zeroAccountsAfterFail}, unprov={originStillUnprovisioned}, retry={retryEnqueued}, log={failureLogged}");
                }

                // Remove falha e executa retry via ReprocessBlockedPurchaseJob (e depois repete CreateAsync)
                reprocessor.OnBeforeCommitForTesting = null;
                var retryJob = new ReprocessBlockedPurchaseJob(reprocessor);
                retryJob.ExecuteAsync(origin.Id, "admin-1").GetAwaiter().GetResult();
            }

            // Chamada principal (ou repetida após retry)
            var res1 = releaseService.CreateAsync(originOrderId, "Motivo válido de liberação", "admin-1").GetAwaiter().GetResult();
            // Repetição idempotente: nunca duplica contas nem e-mails!
            var res2 = releaseService.CreateAsync(originOrderId, "Motivo válido de liberação", "admin-1").GetAwaiter().GetResult();

            var users = harness.Db.Users.AsNoTracking().ToList();
            var subs = harness.Db.PlanSubscriptions.AsNoTracking().ToList();
            var grants = harness.Db.BlockReleaseGrants.AsNoTracking().ToList();
            var processedOrigin = harness.Db.ProcessedCheckoutEvents.AsNoTracking()
                .Single(p => p.ExternalOrderId == originOrderId);

            // ProcessedCheckoutEvent original permanece intacto (BlockedNoProvisioning)
            if (processedOrigin.ProvisionedUserId != ProcessCheckoutEventJob.BlockedNoProvisioningMarker)
            {
                return false.ToProperty().Label("ProcessedCheckoutEvent original foi alterado indevidamente.");
            }

            // Nenhuma revelação de PII auditada (CategoryAuditPiiReveal) foi gerada pelo reprocessamento interno!
            var piiRevealGenerated = harness.Db.Logs.AsNoTracking()
                .Any(l => l.EntityType == CheckoutAuditTrailService.CategoryAuditPiiReveal);
            if (piiRevealGenerated)
            {
                return false.ToProperty().Label("Reprocessamento interno não pode gerar CategoryAuditPiiReveal!");
            }

            // Grant sempre existe (1 única liberação válida)
            if (grants.Count != 1)
            {
                return false.ToProperty().Label($"Grants esperados=1, atual={grants.Count}");
            }

            // Compra futura (BlockedAtUtc > GrantedAtUtc) e sibling devolvida NUNCA são provisionadas!
            var futureAfter = harness.Db.BlockedPurchases.AsNoTracking().Single(b => b.Id == futureBlocked.Id);
            if (futureAfter.ProvisionedAtUtc.HasValue)
            {
                return false.ToProperty().Label("BlockedPurchase futura foi provisionada indevidamente.");
            }

            if (siblingRefunded is not null)
            {
                var sibRefAfter = harness.Db.BlockedPurchases.AsNoTracking().Single(b => b.Id == siblingRefunded.Id);
                if (sibRefAfter.ProvisionedAtUtc.HasValue)
                {
                    return false.ToProperty().Label("BlockedPurchase irmã devolvida foi provisionada indevidamente.");
                }
            }

            var expectedAccounts = (scenario.OriginRefunded ? 0 : 1) + (scenario.HasSiblingPending ? 1 : 0);

            if (scenario.OriginRefunded)
            {
                var originAfter = harness.Db.BlockedPurchases.AsNoTracking().Single(b => b.Id == origin.Id);
                return (res1.Status == BlockReleaseStatus.RefundedConflict
                    && res1.ErrorCode == BlockReleaseService.CodeAlreadyRefunded
                    && !originAfter.ProvisionedAtUtc.HasValue
                    && users.Count == expectedAccounts
                    && subs.Count == expectedAccounts)
                    .ToProperty()
                    .Label($"OriginRefunded: status={res1.Status}, users={users.Count}/{expectedAccounts}");
            }

            // Origem provisionada uma única vez; no máximo 1 e-mail de Welcome por ExternalOrderId
            var welcomeByOrigin = harness.Scheduler.EnqueuedEmails
                .Count(e => e.EmailType == CheckoutEmailType.Welcome && e.ExternalOrderId == originOrderId);

            // Após provisionamento, order_refunded do pedido provisionado segue fluxo NORMAL (BlockedPurchaseReleaseHandler devolve Handled=false)!
            var releaseHandler = new BlockedPurchaseReleaseHandler(harness.Db, harness.AuditTrail, timeProvider: clock);
            var postProvisionRefund = releaseHandler.TryHandleBlockedPurchaseRefundAsync(new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = originOrderId,
                EventType = CheckoutEventType.OrderRefunded,
                ReceivedAtUtc = now.AddMinutes(30)
            }).GetAwaiter().GetResult();

            // E para a BlockedPurchase futura ainda pendente, segue o DESVIO do Req 11 (Handled=true)!
            var stillPendingRefund = releaseHandler.TryHandleBlockedPurchaseRefundAsync(new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = futureBlocked.ExternalOrderId,
                EventType = CheckoutEventType.OrderRefunded,
                ReceivedAtUtc = now.AddMinutes(30)
            }).GetAwaiter().GetResult();

            return (users.Count == expectedAccounts
                && subs.Count == expectedAccounts
                && welcomeByOrigin == 1
                && res2.Status == BlockReleaseStatus.ReusedOrAlreadyProvisioned
                && !postProvisionRefund.HandledAsBlockedPurchase
                && stillPendingRefund.HandledAsBlockedPurchase)
                .ToProperty()
                .Label($"Provisioned: users={users.Count}/{expectedAccounts}, welcome={welcomeByOrigin}, res2={res2.Status}, postProvHandled={postProvisionRefund.HandledAsBlockedPurchase}, pendingHandled={stillPendingRefund.HandledAsBlockedPurchase}");
        }

        public sealed record ReprocessScenario(
            bool OriginRefunded,
            bool HasSiblingPending,
            bool HasSiblingRefunded,
            bool InjectFailureFirstAttempt);

        public static class ReprocessScenarioArb
        {
            public static Arbitrary<ReprocessScenario> Arbitrary()
            {
                var gen = from originRef in Arb.Generate<bool>()
                          from sibPend in Arb.Generate<bool>()
                          from sibRef in Arb.Generate<bool>()
                          from injectFail in Arb.Generate<bool>()
                          select new ReprocessScenario(originRef, sibPend, sibRef, injectFail);
                return gen.ToArbitrary();
            }
        }
    }
}
