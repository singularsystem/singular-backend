using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SingularSystem.Configuration;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Security;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    public sealed class RecordingCheckoutJobScheduler : ICheckoutJobScheduler
    {
        public List<(Guid AuditEventId, CheckoutIdempotencyKey Key, string JobId)> EnqueuedEvents { get; } = new();
        public List<CheckoutEmailDispatchRequest> EnqueuedEmails { get; } = new();
        public List<(string OrderId, Guid AuditEventId, string Reason, int Attempts)> EnqueuedAlerts { get; } = new();
        public List<(Guid BlockedPurchaseId, string? AdminUserId)> EnqueuedBlockedReprocesses { get; } = new();
        public bool FailNextEventEnqueue { get; set; }
        public Func<Guid, CheckoutIdempotencyKey, Task>? OnEventEnqueuedAsync { get; set; }

        public string EnqueueProcessEvent(Guid auditEventId, CheckoutIdempotencyKey key)
        {
            if (FailNextEventEnqueue)
            {
                throw new InvalidOperationException("Simulated Hangfire enqueue outage");
            }

            var jobId = CheckoutJobIds.ForEvent(key.Gateway, key.ExternalOrderId, key.EventType);
            EnqueuedEvents.Add((auditEventId, key, jobId));
            return jobId;
        }

        public string EnqueueEmail(CheckoutEmailDispatchRequest request)
        {
            EnqueuedEmails.Add(request);
            return CheckoutJobIds.ForEmail(request.Gateway, request.ExternalOrderId, request.EmailType.ToString());
        }

        public string EnqueueInternalAlert(string externalOrderId, Guid auditEventId, string sanitizedReason, int totalAttempts)
        {
            EnqueuedAlerts.Add((externalOrderId, auditEventId, sanitizedReason, totalAttempts));
            return $"alert-{externalOrderId}";
        }

        public string EnqueueReprocessBlockedPurchase(Guid blockedPurchaseId, string? adminUserId)
        {
            EnqueuedBlockedReprocesses.Add((blockedPurchaseId, adminUserId));
            return $"reprocess-blocked-{blockedPurchaseId:N}";
        }
    }

    public sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }

    public sealed class CheckoutWebhookControllerPropertyTests
    {
        private const string Secret = "kiwify-test-secret-2026";
        private static readonly HashSet<string> ClosedAuditResults = new(StringComparer.Ordinal)
        {
            CheckoutAuditEvent.ResultAceito,
            CheckoutAuditEvent.ResultRejeitado,
            CheckoutAuditEvent.ResultDuplicado,
            CheckoutAuditEvent.ResultNaoMapeado
        };

        private static (
            CheckoutWebhookController Controller,
            AppDbContext Db,
            RecordingCheckoutJobScheduler Scheduler,
            CapturingLogger<CheckoutWebhookController> Logger,
            CheckoutAuditTrailService AuditTrail)
            CreateHarness(string? webhookSecret = Secret)
        {
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"webhook-ctrl-{Guid.NewGuid()}")
                .Options);

            var adapter = new KiwifyGatewayAdapter(new KiwifyCheckoutOptions
            {
                WebhookToken = webhookSecret ?? string.Empty,
                SignatureParam = "signature",
                HmacAlgorithm = "SHA1"
            });

            var protector = new CheckoutPayloadProtector(new EphemeralDataProtectionProvider());
            var auditLogger = new CapturingLogger<CheckoutAuditTrailService>();
            var auditTrail = new CheckoutAuditTrailService(db, protector, auditLogger);
            var scheduler = new RecordingCheckoutJobScheduler();
            var ctrlLogger = new CapturingLogger<CheckoutWebhookController>();

            var selector = new CheckoutGatewayAdapterSelector(new ICheckoutGatewayAdapter[] { adapter });
            var controller = new CheckoutWebhookController(selector, db, auditTrail, scheduler, ctrlLogger);
            return (controller, db, scheduler, ctrlLogger, auditTrail);
        }

        private static void ConfigureRequest(
            CheckoutWebhookController controller,
            byte[] body,
            string? signature,
            bool setContentLength = true)
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = HttpMethods.Post;
            httpContext.Request.ContentType = "application/json";
            httpContext.Request.Body = new MemoryStream(body);
            if (setContentLength)
            {
                httpContext.Request.ContentLength = body.Length;
            }

            if (signature is not null)
            {
                httpContext.Request.QueryString = new QueryString($"?signature={Uri.EscapeDataString(signature)}");
            }

            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 3: Fast-ack estrutural — nenhum efeito antes da resposta
        // Validates: Requirements 1.2, 7.1, 7.2, 7.7
        [Property(MaxTest = 100)]
        public Property Fast_ack_enqueues_exactly_one_job_with_zero_sync_business_effects(PositiveInt orderNum, NonEmptyString productSeed)
        {
            var (controller, db, scheduler, _, _) = CreateHarness();
            using (db)
            {
                var orderId = $"ord-fast-{orderNum.Get}";
                var payload = JsonSerializer.Serialize(new
                {
                    order_id = orderId,
                    webhook_event_type = "order_approved",
                    order_status = "paid",
                    Customer = new { email = $"buyer{orderNum.Get}@exemplo.com", full_name = "Maria Silva" },
                    Product = new { product_id = "kiwify-plan-standard" }
                });
                var body = Encoding.UTF8.GetBytes(payload);
                var sig = KiwifyGatewayAdapter.ComputeSignatureHex(body, Secret);

                ConfigureRequest(controller, body, sig);

                var sw = Stopwatch.StartNew();
                var result = controller.Webhook(CancellationToken.None).GetAwaiter().GetResult();
                sw.Stop();

                var is200 = result is OkObjectResult;
                var oneJob = scheduler.EnqueuedEvents.Count == 1;
                var noUsers = db.Users.Count() == 0;
                var noSubs = db.PlanSubscriptions.Count() == 0;
                var noEmails = scheduler.EnqueuedEmails.Count == 0;
                var noProcessedYet = db.ProcessedCheckoutEvents.Count() == 0;
                var fastEnough = sw.ElapsedMilliseconds < 800;

                return (is200 && oneJob && noUsers && noSubs && noEmails && noProcessedYet && fastEnough)
                    .ToProperty()
                    .Label($"200={is200}, oneJob={oneJob}, noUsers={noUsers}, noSubs={noSubs}, noEmails={noEmails}, noProcessed={noProcessedYet}, ms={sw.ElapsedMilliseconds}");
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 4: JSON malformado → 400 sem registro
        // Validates: Requirements 1.7
        [Property(MaxTest = 100)]
        public Property Malformed_json_with_valid_hmac_returns_400_without_idempotency_or_job(PositiveInt seed)
        {
            var malformedSamples = new[]
            {
                "{not-json",
                "{\"order_id\": ",
                "[1, 2, 3]",
                "\"just a string\"",
                "12345",
                "   ",
                "{broken: true}"
            };

            var (controller, db, scheduler, _, _) = CreateHarness();
            using (db)
            {
                var raw = malformedSamples[seed.Get % malformedSamples.Length] + new string(' ', seed.Get % 5);
                var body = Encoding.UTF8.GetBytes(raw);
                var sig = KiwifyGatewayAdapter.ComputeSignatureHex(body, Secret);

                ConfigureRequest(controller, body, sig);
                var result = controller.Webhook(CancellationToken.None).GetAwaiter().GetResult();

                var is400 = result is BadRequestObjectResult;
                var noProcessed = db.ProcessedCheckoutEvents.Count() == 0;
                var noJob = scheduler.EnqueuedEvents.Count == 0;

                return (is400 && noProcessed && noJob)
                    .ToProperty()
                    .Label($"400={is400}, noProcessed={noProcessed}, noJob={noJob}");
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 5: Corpo oversized → 413 sem efeito
        // Validates: Requirements 2.8, 7.8
        [Property(MaxTest = 100)]
        public Property Oversized_body_returns_413_and_exact_limit_is_not_413(bool exceedLimit, bool omitContentLength)
        {
            var (controller, db, scheduler, _, _) = CreateHarness();
            using (db)
            {
                var size = exceedLimit
                    ? CheckoutWebhookController.MaxPayloadBytes + 1
                    : CheckoutWebhookController.MaxPayloadBytes;

                // Constrói JSON válido de tamanho exato para testar fronteira 1.048.576 vs 1.048.577
                const string prefix = "{\"order_id\":\"ord-size\",\"webhook_event_type\":\"pix_created\",\"pad\":\"";
                const string suffix = "\"}";
                var padLen = size - prefix.Length - suffix.Length;
                var body = new byte[size];
                Encoding.ASCII.GetBytes(prefix, 0, prefix.Length, body, 0);
                Array.Fill(body, (byte)'a', prefix.Length, padLen);
                Encoding.ASCII.GetBytes(suffix, 0, suffix.Length, body, prefix.Length + padLen);

                var sig = KiwifyGatewayAdapter.ComputeSignatureHex(body, Secret);
                ConfigureRequest(controller, body, sig, setContentLength: !omitContentLength);

                var result = controller.Webhook(CancellationToken.None).GetAwaiter().GetResult();

                if (exceedLimit)
                {
                    var is413 = result is ObjectResult { StatusCode: StatusCodes.Status413PayloadTooLarge };
                    var noProcessed = db.ProcessedCheckoutEvents.Count() == 0;
                    var noJob = scheduler.EnqueuedEvents.Count == 0;
                    return (is413 && noProcessed && noJob)
                        .ToProperty()
                        .Label($"exceedLimit={exceedLimit}, omitLen={omitContentLength}: 413={is413}, noProcessed={noProcessed}, noJob={noJob}");
                }

                var not413 = result is not ObjectResult { StatusCode: StatusCodes.Status413PayloadTooLarge };
                return not413.ToProperty().Label($"Exact 1MB should not return 413, got {result.GetType().Name}");
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 9: Tipo desconhecido → auditoria sem efeito
        // Validates: Requirements 1.5
        [Property(MaxTest = 100)]
        public Property Unknown_event_type_returns_200_with_nao_mapeado_audit_and_zero_effect(PositiveInt seed)
        {
            var unknownTypes = new[]
            {
                "pix_created", "billet_created", "order_rejected",
                "cart_abandoned", $"custom_unknown_{seed.Get}"
            };

            var (controller, db, scheduler, _, _) = CreateHarness();
            using (db)
            {
                var rawType = unknownTypes[seed.Get % unknownTypes.Length];
                var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    order_id = $"ord-unk-{seed.Get}",
                    webhook_event_type = rawType,
                    order_status = "waiting_payment"
                }));
                var sig = KiwifyGatewayAdapter.ComputeSignatureHex(body, Secret);

                ConfigureRequest(controller, body, sig);
                var result = controller.Webhook(CancellationToken.None).GetAwaiter().GetResult();

                var is200 = result is OkObjectResult;
                var auditRows = db.CheckoutAuditEvents.AsNoTracking().ToList();
                var exactlyOneNaoMapeado = auditRows.Count == 1 && auditRows[0].Result == CheckoutAuditEvent.ResultNaoMapeado;
                var noJob = scheduler.EnqueuedEvents.Count == 0;
                var noProcessed = db.ProcessedCheckoutEvents.Count() == 0;

                return (is200 && exactlyOneNaoMapeado && noJob && noProcessed)
                    .ToProperty()
                    .Label($"200={is200}, audit={auditRows.Count}/{auditRows.FirstOrDefault()?.Result}, noJob={noJob}");
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 19: Auditoria exatamente-uma, conjunto fechado, isolada
        // Validates: Requirements 10.1, 8.10
        [Property(MaxTest = 100)]
        public Property Every_checkout_request_inserts_exactly_one_closed_set_audit_row_isolated_from_signature_dedup(PositiveInt scenarioSeed)
        {
            var (controller, db, _, _, _) = CreateHarness();
            using (db)
            {
                // Semeia um registro em ProcessedWebhookEvents (assinatura NeckSign) para garantir isolamento total
                db.ProcessedWebhookEvents.Add(new ProcessedWebhookEvent
                {
                    Provider = SignatureProvider.NeckSign,
                    EnvelopeOrDocumentToken = $"env-sig-{scenarioSeed.Get}",
                    EventState = "envelope.signed",
                    ProcessedAt = DateTime.UtcNow
                });
                db.SaveChanges();

                var scenario = scenarioSeed.Get % 4;
                byte[] body;
                string? sig;

                if (scenario == 0)
                {
                    // aceito
                    body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        order_id = $"ord-acc-{scenarioSeed.Get}",
                        webhook_event_type = "order_approved",
                        Customer = new { email = "ok@exemplo.com" },
                        Product = new { product_id = "kiwify-plan-standard" }
                    }));
                    sig = KiwifyGatewayAdapter.ComputeSignatureHex(body, Secret);
                }
                else if (scenario == 1)
                {
                    // rejeitado (HMAC inválido)
                    body = Encoding.UTF8.GetBytes("{\"order_id\":\"ord-bad\",\"webhook_event_type\":\"order_approved\"}");
                    sig = "0000000000000000000000000000000000000000";
                }
                else if (scenario == 2)
                {
                    // duplicado
                    var dupOrder = $"ord-dup-{scenarioSeed.Get}";
                    db.ProcessedCheckoutEvents.Add(new ProcessedCheckoutEvent
                    {
                        Gateway = "Kiwify",
                        ExternalOrderId = dupOrder,
                        EventType = "order_approved",
                        ProcessedAtUtc = DateTime.UtcNow
                    });
                    db.SaveChanges();

                    body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        order_id = dupOrder,
                        webhook_event_type = "order_approved"
                    }));
                    sig = KiwifyGatewayAdapter.ComputeSignatureHex(body, Secret);
                }
                else
                {
                    // nao-mapeado
                    body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        order_id = $"ord-nm-{scenarioSeed.Get}",
                        webhook_event_type = "pix_created"
                    }));
                    sig = KiwifyGatewayAdapter.ComputeSignatureHex(body, Secret);
                }

                ConfigureRequest(controller, body, sig);
                controller.Webhook(CancellationToken.None).GetAwaiter().GetResult();

                var audits = db.CheckoutAuditEvents.AsNoTracking().ToList();
                var exactlyOne = audits.Count == 1;
                var inClosedSet = exactlyOne && ClosedAuditResults.Contains(audits[0].Result);
                var isolated = audits.All(a => !a.ExternalOrderId.StartsWith("env-sig-", StringComparison.Ordinal));

                return (exactlyOne && inClosedSet && isolated)
                    .ToProperty()
                    .Label($"scenario={scenario}, count={audits.Count}, result={audits.FirstOrDefault()?.Result}");
            }
        }

        [Fact]
        public async Task Invalid_hmac_logs_never_leak_body_signature_or_secret()
        {
            var (controller, db, scheduler, logger, _) = CreateHarness();
            await using (db)
            {
                var bodyStr = "{\"order_id\":\"ord-leak-check\",\"Customer\":{\"email\":\"secreto@cliente.com\"}}";
                var body = Encoding.UTF8.GetBytes(bodyStr);
                const string badSig = "abcdef0123456789abcdef0123456789abcdef01";

                ConfigureRequest(controller, body, badSig);
                var result = await controller.Webhook(CancellationToken.None);

                Assert.IsType<UnauthorizedObjectResult>(result);
                Assert.Empty(scheduler.EnqueuedEvents);
                Assert.Empty(db.ProcessedCheckoutEvents);

                var allLogs = string.Join("\n", logger.Messages);
                Assert.DoesNotContain(Secret, allLogs);
                Assert.DoesNotContain(badSig, allLogs);
                Assert.DoesNotContain("secreto@cliente.com", allLogs);
                Assert.DoesNotContain("ord-leak-check", allLogs);
            }
        }

        [Fact]
        public async Task Missing_secret_returns_401_without_exposing_env_name()
        {
            var (controller, db, scheduler, logger, _) = CreateHarness(webhookSecret: "");
            await using (db)
            {
                var body = Encoding.UTF8.GetBytes("{\"order_id\":\"ord-nosecret\",\"webhook_event_type\":\"order_approved\"}");
                ConfigureRequest(controller, body, "0123456789abcdef0123456789abcdef01234567");

                var result = await controller.Webhook(CancellationToken.None);

                var unauth = Assert.IsType<UnauthorizedObjectResult>(result);
                var respJson = JsonSerializer.Serialize(unauth.Value);
                Assert.DoesNotContain("WebhookToken", respJson);
                Assert.DoesNotContain("Checkout:Kiwify", respJson);
                Assert.Empty(scheduler.EnqueuedEvents);
                Assert.Empty(db.ProcessedCheckoutEvents);
            }
        }

        [Fact]
        public async Task Enqueue_failure_retains_encrypted_payload_returns_200_and_reconcile_job_reenqueues()
        {
            var (controller, db, scheduler, _, auditTrail) = CreateHarness();
            await using (db)
            {
                scheduler.FailNextEventEnqueue = true;

                var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    order_id = "ord-reconcile-01",
                    webhook_event_type = "order_approved",
                    Customer = new { email = "reconcile@exemplo.com" },
                    Product = new { product_id = "kiwify-plan-standard" }
                }));
                var sig = KiwifyGatewayAdapter.ComputeSignatureHex(body, Secret);

                ConfigureRequest(controller, body, sig);
                var result = await controller.Webhook(CancellationToken.None);

                // Req 7.6: payload cifrado retido → retorna 200 e sinaliza pendência
                Assert.IsType<OkObjectResult>(result);
                Assert.Empty(scheduler.EnqueuedEvents);
                Assert.Equal(1, await db.CheckoutAuditEvents.CountAsync());
                Assert.Contains(await db.Logs.ToListAsync(), l => l.EntityType == CheckoutAuditTrailService.CategoryEnqueueFailed);

                // Hangfire volta a operar → checkout-reconcile re-enfileira a partir do payload retido
                scheduler.FailNextEventEnqueue = false;
                var reconcileJob = new CheckoutReconcileJob(db, scheduler, auditTrail, new CapturingLogger<CheckoutReconcileJob>());
                var reEnqueued = await reconcileJob.ExecuteAsync();

                Assert.Equal(1, reEnqueued);
                Assert.Single(scheduler.EnqueuedEvents);
                Assert.Equal("ord-reconcile-01", scheduler.EnqueuedEvents[0].Key.ExternalOrderId);

                // Segunda execução do reconcile não deve duplicar enqueue
                var secondRun = await reconcileJob.ExecuteAsync();
                Assert.Equal(0, secondRun);
                Assert.Single(scheduler.EnqueuedEvents);
            }
        }
    }
}
