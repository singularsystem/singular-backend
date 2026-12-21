using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using FsCheck;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Integrations.Checkout;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 5.5: Property 2 — O token nunca aparece em nenhuma saída observável (logs, corpo HTTP, auditoria persistida).
    /// Validates: Requirements 2.7
    /// </summary>
    public sealed class GreennTokenLeakagePropertyTests
    {
        private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
        {
            public StaticOptionsMonitor(T value) => CurrentValue = value;
            public T CurrentValue { get; }
            public T Get(string? name) => CurrentValue;
            public IDisposable? OnChange(Action<T, string?> listener) => null;
        }

        // Feature: migracao-gateway-greenn, Property 2: O token nunca aparece em nenhuma saída observável
        // Validates: Requirements 2.7
        [Fact]
        public void Configured_and_provided_tokens_never_appear_in_logs_responses_or_audit()
        {
            using var harness = new CheckoutTestHarness();
            var body = GreennFixtures.LoadBytes(GreennFixtures.Pix04ContractPaid);

            Prop.ForAll(
                Arb.Default.PositiveInt(),
                Arb.Default.PositiveInt(),
                Arb.Default.Bool(),
                (secretSeed, providedSeed, sendValidToken) =>
                {
                    var configuredToken = $"GRN_CONFIG_SECRET_{secretSeed.Get}_{Guid.NewGuid():N}";
                    var providedToken = sendValidToken
                        ? configuredToken
                        : $"GRN_PROVIDED_HEADER_{providedSeed.Get}_{Guid.NewGuid():N}";

                    var opts = new CheckoutOptions
                    {
                        Kiwify = new KiwifyCheckoutOptions { Enabled = true, WebhookToken = "kiw-secret" },
                        Greenn = new GreennCheckoutOptions { Enabled = true, WebhookToken = configuredToken }
                    };

                    var adapterLogger = new CapturingLogger<GreennGatewayAdapter>();
                    var ctrlLogger = new CapturingLogger<CheckoutWebhookController>();
                    var greennAdapter = new GreennGatewayAdapter(opts.Greenn, adapterLogger);
                    var selector = new CheckoutGatewayAdapterSelector(new ICheckoutGatewayAdapter[] { harness.Adapter, greennAdapter });

                    var controller = new CheckoutWebhookController(
                        selector,
                        harness.Db,
                        harness.AuditTrail,
                        new RecordingCheckoutJobScheduler(),
                        ctrlLogger,
                        new StaticOptionsMonitor<CheckoutOptions>(opts));

                    var ctx = new DefaultHttpContext();
                    ctx.Request.Method = HttpMethods.Post;
                    ctx.Request.Scheme = "https";
                    ctx.Request.ContentType = "application/json";
                    ctx.Request.Body = new MemoryStream(body);
                    ctx.Request.ContentLength = body.Length;
                    ctx.Request.Headers[GreennGatewayAdapter.WebhookTokenHeader] = providedToken;
                    controller.ControllerContext = new ControllerContext { HttpContext = ctx };

                    var result = controller.WebhookGreenn(CancellationToken.None).GetAwaiter().GetResult();

                    var responseBody = result is ObjectResult obj ? JsonSerializer.Serialize(obj.Value) : string.Empty;
                    var allLogs = string.Join("\n", ctrlLogger.Messages.Concat(adapterLogger.Messages));
                    var latestAudit = harness.Db.CheckoutAuditEvents
                        .OrderByDescending(a => a.ReceivedAtUtc)
                        .Take(2)
                        .ToList();
                    var auditText = string.Join("\n", latestAudit.Select(a =>
                        $"{a.Gateway}|{a.ExternalOrderId}|{a.EventType}|{a.Result}|{a.FailureReason}|{a.EncryptedPayload}"));

                    var observable = responseBody + "\n" + allLogs + "\n" + auditText;

                    var leakedConfigured = observable.Contains(configuredToken, StringComparison.Ordinal);
                    var leakedProvided = observable.Contains(providedToken, StringComparison.Ordinal);

                    return (!leakedConfigured && !leakedProvided).ToProperty()
                        .Label($"Token leaked! configured={leakedConfigured} provided={leakedProvided}");
                }).QuickCheckThrowOnFailure();
        }
    }
}
