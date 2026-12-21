using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    public sealed class CheckoutJobPropertyTests
    {
        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 6: Idempotência de efeito único (registro ⟺ efeito, atomicamente)
        // Validates: Requirements 3.1, 3.2, 4.4, 4.8
        [Property(MaxTest = 100)]
        public Property Idempotency_row_and_business_effect_are_strictly_atomic_on_commit_or_rollback(
            PositiveInt seed,
            bool injectFailureBeforeCommit)
        {
            using var harness = new CheckoutTestHarness();
            var orderId = $"ord-atomic-{seed.Get}";
            var email = $"atomic{seed.Get}@exemplo.com";

            var payload = new
            {
                order_id = orderId,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = "Ana Paula" },
                Product = new { product_id = "kiwify-plan-standard" }
            };

            var ackResult = harness.SendSignedWebhookAsync(payload).GetAwaiter().GetResult();
            if (ackResult is not OkObjectResult || harness.Scheduler.EnqueuedEvents.Count != 1)
            {
                return false.ToProperty().Label("Webhook ack failed.");
            }

            var jobItem = harness.Scheduler.EnqueuedEvents[0];

            if (injectFailureBeforeCommit)
            {
                harness.ProcessJob.BeforeCommitTestHook = _ =>
                    throw new IOException("Simulated transient failure before commit");

                var threw = false;
                try
                {
                    harness.ProcessJob.ExecuteAsync(jobItem.AuditEventId, jobItem.JobId).GetAwaiter().GetResult();
                }
                catch (IOException)
                {
                    threw = true;
                }

                // Rollback integral: nem ProcessedCheckoutEvent, nem usuário, nem assinatura, nem e-mail
                var noProcessedRow = harness.Db.ProcessedCheckoutEvents.AsNoTracking().Count() == 0;
                var noUser = harness.Db.Users.AsNoTracking().Count() == 0;
                var noSub = harness.Db.PlanSubscriptions.AsNoTracking().Count() == 0;
                var noEmail = harness.Scheduler.EnqueuedEmails.Count == 0;

                // Reexecução sem falha deve concluir com sucesso a partir do zero (Req 4.8)
                harness.ProcessJob.BeforeCommitTestHook = null;
                harness.ProcessJob.ExecuteAsync(jobItem.AuditEventId, jobItem.JobId).GetAwaiter().GetResult();

                var recoveredRow = harness.Db.ProcessedCheckoutEvents.AsNoTracking().Count() == 1;
                var recoveredUser = harness.Db.Users.AsNoTracking().Count() == 1;
                var recoveredSub = harness.Db.PlanSubscriptions.AsNoTracking().Count() == 1;

                return (threw && noProcessedRow && noUser && noSub && noEmail && recoveredRow && recoveredUser && recoveredSub)
                    .ToProperty()
                    .Label($"Rollback/recovery failed: threw={threw}, noRow={noProcessedRow}, noUser={noUser}, noSub={noSub}, noEmail={noEmail}, recRow={recoveredRow}");
            }
            else
            {
                harness.ProcessJob.ExecuteAsync(jobItem.AuditEventId, jobItem.JobId).GetAwaiter().GetResult();

                var oneRow = harness.Db.ProcessedCheckoutEvents.AsNoTracking().Count() == 1;
                var oneUser = harness.Db.Users.AsNoTracking().Count() == 1;
                var oneSub = harness.Db.PlanSubscriptions.AsNoTracking().Count() == 1;

                // Reexecução após commit deve ser idempotente (nenhuma duplicação)
                harness.ProcessJob.ExecuteAsync(jobItem.AuditEventId, jobItem.JobId).GetAwaiter().GetResult();

                var stillOneRow = harness.Db.ProcessedCheckoutEvents.AsNoTracking().Count() == 1;
                var stillOneUser = harness.Db.Users.AsNoTracking().Count() == 1;
                var stillOneSub = harness.Db.PlanSubscriptions.AsNoTracking().Count() == 1;

                return (oneRow && oneUser && oneSub && stillOneRow && stillOneUser && stillOneSub)
                    .ToProperty()
                    .Label($"Commit/re-exec idempotency failed.");
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 7: N-replays ≡ envio único
        // Validates: Requirements 1.8, 3.4, 3.7, 5.3
        [Property(MaxTest = 100)]
        public Property N_replays_produce_exact_same_final_state_as_single_delivery(PositiveInt orderSeed)
        {
            var replayCount = 2 + (orderSeed.Get % 9); // N entre 2 e 10
            using var harness = new CheckoutTestHarness();

            var orderId = $"ord-replay-{orderSeed.Get}";
            var payload = new
            {
                order_id = orderId,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email = $"replay{orderSeed.Get}@exemplo.com", full_name = "Carlos Lima" },
                Product = new { product_id = "kiwify-plan-golden" }
            };

            // Primeiro envio + processamento completo
            var firstResp = harness.SendSignedWebhookAsync(payload).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true).GetAwaiter().GetResult();

            var all200 = firstResp is OkObjectResult;
            var duplicateResults = 0;

            for (var i = 1; i < replayCount; i++)
            {
                var replayResp = harness.SendSignedWebhookAsync(payload).GetAwaiter().GetResult();
                all200 = all200 && replayResp is OkObjectResult;
                harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true).GetAwaiter().GetResult();
            }

            var audits = harness.Db.CheckoutAuditEvents.AsNoTracking().ToList();
            duplicateResults = audits.Count(a => a.Result == CheckoutAuditEvent.ResultDuplicado);

            var oneUser = harness.Db.Users.AsNoTracking().Count() == 1;
            var oneSub = harness.Db.PlanSubscriptions.AsNoTracking().Count() == 1;
            var oneProcessed = harness.Db.ProcessedCheckoutEvents.AsNoTracking().Count() == 1;
            var oneEmail = harness.EmailService.SentEmails.Count == 1;
            var auditPerRequest = audits.Count == replayCount && duplicateResults == replayCount - 1;

            return (all200 && oneUser && oneSub && oneProcessed && oneEmail && auditPerRequest)
                .ToProperty()
                .Label($"N={replayCount}: 200={all200}, users={harness.Db.Users.Count()}, subs={harness.Db.PlanSubscriptions.Count()}, emails={harness.EmailService.SentEmails.Count}, audits={audits.Count}, dups={duplicateResults}");
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 8: Tipos de evento independentes
        // Validates: Requirements 3.5
        [Property(MaxTest = 100)]
        public Property Distinct_event_types_for_same_external_order_id_are_processed_independently(PositiveInt seed)
        {
            using var harness = new CheckoutTestHarness();
            var orderId = $"ord-indep-{seed.Get}";
            var email = $"indep{seed.Get}@exemplo.com";

            // 1. Compra aprovada
            var approvedPayload = new
            {
                order_id = orderId,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = "Joao Souza" },
                Product = new { product_id = "kiwify-plan-standard" }
            };
            harness.SendSignedWebhookAsync(approvedPayload).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true).GetAwaiter().GetResult();

            var subAfterApprove = harness.Db.PlanSubscriptions.AsNoTracking().SingleOrDefault();

            // 2. Estorno com o MESMO ExternalOrderId
            var refundPayload = new
            {
                order_id = orderId,
                webhook_event_type = "order_refunded",
                order_status = "refunded",
                Customer = new { email, full_name = "Joao Souza" },
                Product = new { product_id = "kiwify-plan-standard" }
            };
            harness.SendSignedWebhookAsync(refundPayload).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true).GetAwaiter().GetResult();

            var processedRows = harness.Db.ProcessedCheckoutEvents.AsNoTracking().ToList();
            var subAfterRefund = harness.Db.PlanSubscriptions.AsNoTracking().SingleOrDefault();

            var approvedActive = subAfterApprove?.Status == SubscriptionStatus.Active;
            var refundedSuspended = subAfterRefund?.Status == SubscriptionStatus.Suspended;
            var twoDistinctIdempotencyRows = processedRows.Count == 2
                && processedRows.Any(r => r.EventType == "order_approved")
                && processedRows.Any(r => r.EventType == "order_refunded");

            return (approvedActive && refundedSuspended && twoDistinctIdempotencyRows)
                .ToProperty()
                .Label($"approvedActive={approvedActive}, refundedSuspended={refundedSuspended}, rows={processedRows.Count}");
        }

        // Task 6.6: Concorrência real — 2 execuções paralelas do mesmo evento contra banco relacional;
        // a restrição UNIQUE decide a corrida e garante exatamente um efeito.
        [Fact]
        public async Task Concurrent_processing_of_same_event_enforces_unique_and_applies_single_effect()
        {
            var sharedDbPath = Path.Combine(Path.GetTempPath(), $"singular-concurrency-{Guid.NewGuid():N}.db");
            try
            {
                using var setupHarness = new CheckoutTestHarness(useTempFileSqlite: true, existingTempDbPath: sharedDbPath);

                // Cria o audit event e compartilha o mesmo DataProtection provider entre os dois workers concorrentes
                var payloadJson = JsonSerializer.Serialize(new
                {
                    order_id = "ord-race-001",
                    webhook_event_type = "order_approved",
                    order_status = "paid",
                    Customer = new { email = "race@exemplo.com", full_name = "Paula Corrida" },
                    Product = new { product_id = "kiwify-plan-standard" }
                });
                var rawBytes = Encoding.UTF8.GetBytes(payloadJson);
                var audit = await setupHarness.AuditTrail.RecordReceptionAsync(
                    "Kiwify", "ord-race-001", "order_approved", "127.0.0.1",
                    CheckoutAuditEvent.ResultAceito, rawBytes,
                    CheckoutJobIds.ForEvent("Kiwify", "ord-race-001", "order_approved"));

                // Dois workers independentes (dois DbContexts distintos sobre o mesmo arquivo SQLite com UNIQUE real)
                var barrier = new SemaphoreSlim(0, 2);
                var arrived = 0;

                async Task RunWorkerAsync()
                {
                    using var workerScope = setupHarness.ServiceProvider.CreateScope();
                    var db = workerScope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var userMgr = workerScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                    var roleMgr = workerScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
                    var auditSvc = new CheckoutAuditTrailService(db, setupHarness.Protector, new CapturingLogger<CheckoutAuditTrailService>());
                    var planRes = new CheckoutProductPlanResolver(db, Microsoft.Extensions.Options.Options.Create(setupHarness.Options));
                    var sched = new RecordingCheckoutJobScheduler();
                    var prov = new ProvisioningService(db, userMgr, roleMgr, planRes, sched, new CapturingLogger<ProvisioningService>());
                    var trans = new SubscriptionTransitionService(db, userMgr, planRes, new CapturingLogger<SubscriptionTransitionService>());
                    var job = new ProcessCheckoutEventJob(
                        db, setupHarness.AdapterSelector, auditSvc, prov, trans, sched,
                        Microsoft.Extensions.Options.Options.Create(setupHarness.Options),
                        new CapturingLogger<ProcessCheckoutEventJob>());

                    job.BeforeCommitTestHook = async _ =>
                    {
                        if (Interlocked.Increment(ref arrived) == 2)
                        {
                            barrier.Release(2);
                        }
                        await barrier.WaitAsync(TimeSpan.FromSeconds(5));
                    };

                    try
                    {
                        await job.ExecuteAsync(audit.Id, CheckoutJobIds.ForEvent("Kiwify", "ord-race-001", "order_approved"));
                    }
                    catch (Exception ex) when (ex.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase)
                                            || ex.InnerException?.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        // Contenção de lock no SQLite em corrida simultânea → reexecução encontra registro já commitado
                        await job.ExecuteAsync(audit.Id, CheckoutJobIds.ForEvent("Kiwify", "ord-race-001", "order_approved"));
                    }
                }

                await Task.WhenAll(RunWorkerAsync(), RunWorkerAsync());

                // Validação final no banco: exatamente 1 registro de idempotência, 1 usuário e 1 assinatura
                setupHarness.Db.ChangeTracker.Clear();
                Assert.Equal(1, await setupHarness.Db.ProcessedCheckoutEvents.AsNoTracking().CountAsync());
                Assert.Equal(1, await setupHarness.Db.Users.AsNoTracking().CountAsync());
                Assert.Equal(1, await setupHarness.Db.PlanSubscriptions.AsNoTracking().CountAsync());
            }
            finally
            {
                if (System.IO.File.Exists(sharedDbPath))
                {
                    try { System.IO.File.Delete(sharedDbPath); } catch { }
                }
            }
        }

        // Task 6.7: Integração de restart — job pendente persistido sobrevive ao restart do serviço
        // (simulado descartando todo o container DI / DbContext e recriando do zero apontando ao mesmo banco + key ring)
        // e executa exatamente uma vez sem duplicar efeito.
        [Fact]
        public async Task Pending_event_persisted_before_service_restart_executes_once_after_restart()
        {
            var sharedDbPath = Path.Combine(Path.GetTempPath(), $"singular-restart-{Guid.NewGuid():N}.db");
            var keysDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"singular-dpkeys-{Guid.NewGuid():N}"));

            try
            {
                var sharedDpProvider = DataProtectionProvider.Create(keysDir);

                // === INSTÂNCIA 1 (antes do restart): recebe webhook, retém payload cifrado, mas serviço cai antes de rodar o job ===
                using (var instance1 = new CheckoutTestHarness(useTempFileSqlite: true, existingTempDbPath: sharedDbPath))
                {
                    var protector1 = new CheckoutPayloadProtector(sharedDpProvider);
                    var auditSvc1 = new CheckoutAuditTrailService(instance1.Db, protector1, new CapturingLogger<CheckoutAuditTrailService>());
                    var failingScheduler = new RecordingCheckoutJobScheduler { FailNextEventEnqueue = true };
                    var ctrl1 = new CheckoutWebhookController(
                        instance1.AdapterSelector, instance1.Db, auditSvc1, failingScheduler,
                        new CapturingLogger<CheckoutWebhookController>());

                    var json = JsonSerializer.Serialize(new
                    {
                        order_id = "ord-restart-001",
                        webhook_event_type = "order_approved",
                        order_status = "paid",
                        Customer = new { email = "restart@exemplo.com", full_name = "Roberto Silva" },
                        Product = new { product_id = "kiwify-plan-standard" }
                    });
                    var body = Encoding.UTF8.GetBytes(json);
                    var sig = KiwifyGatewayAdapter.ComputeSignatureHex(body, CheckoutTestHarness.DefaultSecret);

                    var httpCtx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
                    httpCtx.Request.Method = Microsoft.AspNetCore.Http.HttpMethods.Post;
                    httpCtx.Request.Body = new MemoryStream(body);
                    httpCtx.Request.ContentLength = body.Length;
                    httpCtx.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString($"?signature={sig}");
                    ctrl1.ControllerContext = new ControllerContext { HttpContext = httpCtx };

                    var resp = await ctrl1.Webhook(CancellationToken.None);
                    Assert.IsType<OkObjectResult>(resp);
                    Assert.Equal(0, await instance1.Db.Users.CountAsync());
                }

                // === INSTÂNCIA 2 (após restart): novo ServiceProvider, novo DbContext, mesmas chaves persistidas ===
                using (var instance2 = new CheckoutTestHarness(useTempFileSqlite: true, existingTempDbPath: sharedDbPath))
                {
                    var protector2 = new CheckoutPayloadProtector(sharedDpProvider);
                    var auditSvc2 = new CheckoutAuditTrailService(instance2.Db, protector2, new CapturingLogger<CheckoutAuditTrailService>());
                    var scheduler2 = new RecordingCheckoutJobScheduler();

                    var reconcile = new CheckoutReconcileJob(
                        instance2.Db, scheduler2, auditSvc2, new CapturingLogger<CheckoutReconcileJob>());

                    var recovered = await reconcile.ExecuteAsync();
                    Assert.Equal(1, recovered);
                    Assert.Single(scheduler2.EnqueuedEvents);

                    var processJob2 = new ProcessCheckoutEventJob(
                        instance2.Db, instance2.AdapterSelector, auditSvc2,
                        instance2.ProvisioningService, instance2.TransitionService, scheduler2,
                        Microsoft.Extensions.Options.Options.Create(instance2.Options),
                        new CapturingLogger<ProcessCheckoutEventJob>());

                    var item = scheduler2.EnqueuedEvents[0];
                    await processJob2.ExecuteAsync(item.AuditEventId, item.JobId);

                    // Reexecutar novamente após restart não duplica nada (idempotência)
                    await processJob2.ExecuteAsync(item.AuditEventId, item.JobId);

                    Assert.Equal(1, await instance2.Db.ProcessedCheckoutEvents.AsNoTracking().CountAsync());
                    Assert.Equal(1, await instance2.Db.Users.AsNoTracking().CountAsync());
                    Assert.Equal(1, await instance2.Db.PlanSubscriptions.AsNoTracking().CountAsync());
                }
            }
            finally
            {
                if (System.IO.File.Exists(sharedDbPath))
                {
                    try { System.IO.File.Delete(sharedDbPath); } catch { }
                }
                if (keysDir.Exists)
                {
                    try { keysDir.Delete(recursive: true); } catch { }
                }
            }
        }
    }
}
