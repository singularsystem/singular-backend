using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Jobs;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.Email
{
    public sealed class PasswordResetNoncePropertyTests
    {
        private sealed class FakeBackgroundJobClient : IBackgroundJobClient
        {
            private int _seq;
            public List<(string JobId, Job Job)> CreatedJobs { get; } = new();

            public string Create(Job job, IState state)
            {
                var id = $"job-{Interlocked.Increment(ref _seq)}";
                CreatedJobs.Add((id, job));
                return id;
            }

            public bool ChangeState(string jobId, IState state, string expectedState) => true;
        }

        // Feature: modulo-4-frontend-checkout-primeiro-acesso, Property 23: Nonce_Email garante envios distintos e não deduplicados por pedido de redefinição
        // Validates: Requirements 17.3, 17.4
        [Property(MaxTest = 100)]
        public Property Distinct_nonces_enqueue_and_send_N_emails_while_replaying_same_nonce_deduplicates(PositiveInt rawN)
        {
            var n = (rawN.Get % 5) + 2; // 2..6 pedidos consecutivos para a mesma conta
            using var harness = new CheckoutTestHarness();

            var fakeBg = new FakeBackgroundJobClient();
            var scheduler = new HangfireCheckoutJobScheduler(
                fakeBg,
                Options.Create(new CheckoutOptions()),
                NullLogger<HangfireCheckoutJobScheduler>.Instance);

            var externalOrderId = $"pwreset-{Guid.NewGuid():N}";
            var nonces = new HashSet<string>(StringComparer.Ordinal);
            var jobIds = new HashSet<string>(StringComparer.Ordinal);
            CheckoutEmailDispatchRequest? firstRequest = null;

            for (var i = 0; i < n; i++)
            {
                var nonce = Guid.NewGuid().ToString("N");
                nonces.Add(nonce);

                var req = new CheckoutEmailDispatchRequest(
                    Gateway: "Kiwify",
                    ExternalOrderId: externalOrderId,
                    EmailType: CheckoutEmailType.PasswordReset,
                    RecipientEmail: "cliente@exemplo.com",
                    RecipientName: "Cliente Teste",
                    FirstAccessToken: $"token-reset-{i}-{nonce}",
                    ResendNonce: nonce);

                firstRequest ??= req;

                var jobId = scheduler.EnqueueEmail(req);
                jobIds.Add(jobId);

                harness.EmailJob.ExecuteAsync(req).GetAwaiter().GetResult();
            }

            // Reenvio do MESMO job (mesmo nonce): deve ser deduplicado tanto no scheduler quanto no job
            var replayedJobId = scheduler.EnqueueEmail(firstRequest!);
            harness.EmailJob.ExecuteAsync(firstRequest!).GetAwaiter().GetResult();

            var distinctNoncesOk = nonces.Count == n;
            var allEnqueuedOk = fakeBg.CreatedJobs.Count == n && jobIds.Count == n;
            var replaySchedulerDedupOk = jobIds.Contains(replayedJobId) && fakeBg.CreatedJobs.Count == n;
            var exactSendCountOk = harness.EmailService.SentEmails.Count == n;

            return (distinctNoncesOk && allEnqueuedOk && replaySchedulerDedupOk && exactSendCountOk)
                .ToProperty()
                .Label($"n={n}, enqueued={fakeBg.CreatedJobs.Count}, sent={harness.EmailService.SentEmails.Count}");
        }
    }
}
