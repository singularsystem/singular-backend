using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class PurchaseBlockFailurePropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 24: Falha na consulta de bloqueio não deixa estado parcial
        // Validates: Requirements 8.13
        [Property(MaxTest = 100)]
        public Property Query_failure_during_block_evaluation_leaves_no_partial_state_and_signals_retry(NonEmptyString errorDetail)
        {
            using var harness = new CheckoutTestHarness();
            var options = new CheckoutOptions
            {
                Kiwify = harness.Options.Kiwify,
                HashCpfSecret = "segredo-p24-teste",
                Retry = new CheckoutRetryOptions { Attempts = 3, DelaySeconds = 60 }
            };
            var monitor = new MutableOptionsMonitor<CheckoutOptions>(options);
            var hashService = new HashCpfService(monitor);
            var blockService = new PurchaseBlockService(harness.Db, monitor, harness.Scheduler, harness.AuditTrail)
            {
                OnBeforeQueryForTesting = _ => throw new TimeoutException($"Falha simulada na consulta: {errorDetail.Get}")
            };

            var job = new ProcessCheckoutEventJob(
                harness.Db,
                harness.AdapterSelector,
                harness.AuditTrail,
                harness.ProvisioningService,
                harness.TransitionService,
                harness.Scheduler,
                Microsoft.Extensions.Options.Options.Create(options),
                harness.ProcessJobLogger,
                hashCpfService: hashService,
                purchaseBlockService: blockService);

            var orderId = $"ord-p24-{Guid.NewGuid():N}";
            var payload = new
            {
                order_id = orderId,
                webhook_event_type = "order_approved",
                Customer = new
                {
                    email = $"buyer-{orderId}@escola.edu.br",
                    full_name = "Comprador Falha",
                    CPF = "123.456.789-01"
                },
                Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
            };

            var rawBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            var audit = harness.AuditTrail.RecordReceptionAsync(
                "Kiwify", orderId, "order_approved", "198.51.100.1",
                CheckoutAuditEvent.ResultAceito, rawBytes).GetAwaiter().GetResult();

            Exception? thrown = null;
            try
            {
                job.ExecuteAsync(audit.Id, $"job-{orderId}").GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            var usersCount = harness.Db.Users.AsNoTracking().Count();
            var subsCount = harness.Db.PlanSubscriptions.AsNoTracking().Count();
            var blockedCount = harness.Db.BlockedPurchases.AsNoTracking().Count();
            var processedCount = harness.Db.ProcessedCheckoutEvents.AsNoTracking().Count();
            var emailsCount = harness.Scheduler.EnqueuedEmails.Count;

            return (thrown is TimeoutException
                && usersCount == 0
                && subsCount == 0
                && blockedCount == 0
                && processedCount == 0
                && emailsCount == 0)
                .ToProperty()
                .Label($"thrown={thrown?.GetType().Name}, users={usersCount}, subs={subsCount}, blocked={blockedCount}, processed={processedCount}, emails={emailsCount}");
        }
    }
}
