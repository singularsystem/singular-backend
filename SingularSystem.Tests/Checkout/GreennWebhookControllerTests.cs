using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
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
    /// Task 5.4: Testes da rota <c>POST api/v1/integrations/checkout/webhook/greenn</c>,
    /// convivência com <c>POST .../webhook</c> e Property 19 (resposta 401 indistinguível).
    /// Validates: Requirements 2.5, 2.6, 2.8, 5.2, 5.3, 5.7, 5.8, 12.1, 12.2, 12.4, 13.10
    /// </summary>
    public sealed class GreennWebhookControllerTests
    {
        private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
        {
            public StaticOptionsMonitor(T value) => CurrentValue = value;
            public T CurrentValue { get; }
            public T Get(string? name) => CurrentValue;
            public IDisposable? OnChange(Action<T, string?> listener) => null;
        }

        private static (CheckoutWebhookController Controller, CheckoutTestHarness Harness) BuildController(
            CheckoutOptions? options = null)
        {
            var opts = options ?? new CheckoutOptions
            {
                Kiwify = new KiwifyCheckoutOptions { Enabled = true, WebhookToken = CheckoutTestHarness.DefaultSecret },
                Greenn = new GreennCheckoutOptions { Enabled = true, WebhookToken = CheckoutTestHarness.DefaultGreennSecret }
            };
            var harness = new CheckoutTestHarness(customOptions: opts);
            var controller = new CheckoutWebhookController(
                harness.AdapterSelector,
                harness.Db,
                harness.AuditTrail,
                harness.Scheduler,
                harness.WebhookLogger,
                new StaticOptionsMonitor<CheckoutOptions>(opts));
            return (controller, harness);
        }

        private static DefaultHttpContext BuildGreennHttpContext(
            byte[] body,
            string? tokenHeader,
            bool isHttps = true,
            string? forwardedProto = null)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = HttpMethods.Post;
            ctx.Request.Scheme = isHttps ? "https" : "http";
            ctx.Request.ContentType = "application/json";
            ctx.Request.Body = new MemoryStream(body);
            ctx.Request.ContentLength = body.Length;

            if (forwardedProto is not null)
            {
                ctx.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
            }

            if (tokenHeader is not null)
            {
                ctx.Request.Headers[GreennGatewayAdapter.WebhookTokenHeader] = tokenHeader;
            }

            return ctx;
        }

        // Feature: migracao-gateway-greenn, Property 19: A resposta 401 do webhook é indistinguível entre as causas de rejeição do token
        // Validates: Requirements 12.4
        [Fact]
        public void Unauthorized_401_response_is_indistinguishable_across_absent_wrong_same_length_and_wrong_different_length_token()
        {
            using var sharedHarness = new CheckoutTestHarness();
            var body = GreennFixtures.LoadBytes(GreennFixtures.Pix04ContractPaid);

            Prop.ForAll(Arb.Default.NonEmptyString(), secretRaw =>
            {
                var secret = secretRaw.Get.Trim();
                if (secret.Length < 4)
                {
                    secret = "greenn-secret-p19-default";
                }

                var opts = new CheckoutOptions
                {
                    Kiwify = new KiwifyCheckoutOptions { Enabled = true, WebhookToken = "kiw-tok" },
                    Greenn = new GreennCheckoutOptions { Enabled = true, WebhookToken = secret }
                };
                var greennAdapter = new GreennGatewayAdapter(opts.Greenn);
                var selector = new CheckoutGatewayAdapterSelector(new ICheckoutGatewayAdapter[] { sharedHarness.Adapter, greennAdapter });
                var scheduler = new RecordingCheckoutJobScheduler();
                var ctrl = new CheckoutWebhookController(
                    selector,
                    sharedHarness.Db,
                    sharedHarness.AuditTrail,
                    scheduler,
                    new CapturingLogger<CheckoutWebhookController>(),
                    new StaticOptionsMonitor<CheckoutOptions>(opts));

                var flippedChar = secret[0] == 'A' ? 'B' : 'A';
                var sameLenWrong = flippedChar + secret[1..];
                var diffLenWrong = secret + "_extra";

                string?[] causes = { null, sameLenWrong, diffLenWrong };
                var serializedBodies = new string[causes.Length];

                for (var i = 0; i < causes.Length; i++)
                {
                    ctrl.ControllerContext = new ControllerContext
                    {
                        HttpContext = BuildGreennHttpContext(body, causes[i], isHttps: true)
                    };

                    var result = ctrl.WebhookGreenn(CancellationToken.None).GetAwaiter().GetResult();
                    if (result is not UnauthorizedObjectResult unauth)
                    {
                        return false.ToProperty().Label($"Cause {i} returned {result.GetType().Name} instead of 401.");
                    }

                    serializedBodies[i] = JsonSerializer.Serialize(unauth.Value);

                    if (scheduler.EnqueuedEvents.Count != 0)
                    {
                        return false.ToProperty().Label($"Cause {i} enqueued an event.");
                    }
                }

                var identical = serializedBodies[0] == serializedBodies[1] && serializedBodies[1] == serializedBodies[2];
                return identical.ToProperty()
                    .Label($"Bodies differed: [0]={serializedBodies[0]} [1]={serializedBodies[1]} [2]={serializedBodies[2]}");
            }).QuickCheckThrowOnFailure();
        }

        [Fact]
        public async Task Greenn_route_returns_404_when_Greenn_disabled_and_Kiwify_returns_404_when_Kiwify_disabled()
        {
            var greennOffOpts = new CheckoutOptions
            {
                Kiwify = new KiwifyCheckoutOptions { Enabled = true, WebhookToken = CheckoutTestHarness.DefaultSecret },
                Greenn = new GreennCheckoutOptions { Enabled = false, WebhookToken = CheckoutTestHarness.DefaultGreennSecret }
            };
            var (ctrl1, h1) = BuildController(greennOffOpts);
            using (h1)
            {
                ctrl1.ControllerContext = new ControllerContext
                {
                    HttpContext = BuildGreennHttpContext(GreennFixtures.LoadBytes(GreennFixtures.Pix04ContractPaid), CheckoutTestHarness.DefaultGreennSecret)
                };
                var res = await ctrl1.WebhookGreenn(CancellationToken.None);
                Assert.IsType<NotFoundResult>(res);
                Assert.Empty(h1.Db.CheckoutAuditEvents);
                Assert.Empty(h1.Scheduler.EnqueuedEvents);
            }

            var kiwifyOffOpts = new CheckoutOptions
            {
                Kiwify = new KiwifyCheckoutOptions { Enabled = false, WebhookToken = CheckoutTestHarness.DefaultSecret },
                Greenn = new GreennCheckoutOptions { Enabled = true, WebhookToken = CheckoutTestHarness.DefaultGreennSecret }
            };
            var (ctrl2, h2) = BuildController(kiwifyOffOpts);
            using (h2)
            {
                ctrl2.ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext()
                };
                var res = await ctrl2.Webhook(CancellationToken.None);
                Assert.IsType<NotFoundResult>(res);
                Assert.Empty(h2.Db.CheckoutAuditEvents);
            }
        }

        [Fact]
        public async Task Greenn_route_rejects_HTTP_without_https_forwarded_proto_with_401_and_accepts_X_Forwarded_Proto_https()
        {
            var body = GreennFixtures.LoadBytes(GreennFixtures.Pix04ContractPaid);

            var (ctrl1, h1) = BuildController();
            using (h1)
            {
                ctrl1.ControllerContext = new ControllerContext
                {
                    HttpContext = BuildGreennHttpContext(body, CheckoutTestHarness.DefaultGreennSecret, isHttps: false, forwardedProto: null)
                };
                var res = await ctrl1.WebhookGreenn(CancellationToken.None);
                Assert.IsType<UnauthorizedObjectResult>(res);
                Assert.Empty(h1.Scheduler.EnqueuedEvents);
            }

            var (ctrl2, h2) = BuildController();
            using (h2)
            {
                ctrl2.ControllerContext = new ControllerContext
                {
                    HttpContext = BuildGreennHttpContext(body, CheckoutTestHarness.DefaultGreennSecret, isHttps: false, forwardedProto: "https")
                };
                var res = await ctrl2.WebhookGreenn(CancellationToken.None);
                Assert.IsType<OkObjectResult>(res);
                Assert.Single(h2.Scheduler.EnqueuedEvents);
                var audit = Assert.Single(h2.Db.CheckoutAuditEvents);
                Assert.Equal("Greenn", audit.Gateway);
            }
        }

        [Fact]
        public async Task Greenn_route_returns_413_above_1MB_before_validating_token()
        {
            var (ctrl, h) = BuildController();
            using (h)
            {
                var oversized = new byte[CheckoutWebhookController.MaxPayloadBytes + 1];
                Array.Fill(oversized, (byte)'a');

                // Sem token e sem HTTPS: mesmo assim 413 tem precedência (Req 12.2)
                ctrl.ControllerContext = new ControllerContext
                {
                    HttpContext = BuildGreennHttpContext(oversized, tokenHeader: null, isHttps: false)
                };

                var res = await ctrl.WebhookGreenn(CancellationToken.None);
                var statusResult = Assert.IsType<ObjectResult>(res);
                Assert.Equal(StatusCodes.Status413PayloadTooLarge, statusResult.StatusCode);
            }
        }

        [Fact]
        public async Task Greenn_route_validates_token_before_parsing_so_malformed_body_without_token_returns_401_not_400()
        {
            var (ctrl, h) = BuildController();
            using (h)
            {
                var malformed = Encoding.UTF8.GetBytes("{not-json");
                ctrl.ControllerContext = new ControllerContext
                {
                    HttpContext = BuildGreennHttpContext(malformed, tokenHeader: "wrong-token", isHttps: true)
                };

                var res = await ctrl.WebhookGreenn(CancellationToken.None);
                Assert.IsType<UnauthorizedObjectResult>(res);
            }
        }

        [Fact]
        public async Task Greenn_route_returns_same_config_error_401_when_secret_not_configured_without_env_name()
        {
            var noSecretOpts = new CheckoutOptions
            {
                Kiwify = new KiwifyCheckoutOptions { Enabled = true, WebhookToken = CheckoutTestHarness.DefaultSecret },
                Greenn = new GreennCheckoutOptions { Enabled = true, WebhookToken = "" }
            };
            var (ctrl, h) = BuildController(noSecretOpts);
            using (h)
            {
                ctrl.ControllerContext = new ControllerContext
                {
                    HttpContext = BuildGreennHttpContext(GreennFixtures.LoadBytes(GreennFixtures.Pix04ContractPaid), "any-token", isHttps: true)
                };

                var res = await ctrl.WebhookGreenn(CancellationToken.None);
                var unauth = Assert.IsType<UnauthorizedObjectResult>(res);
                var json = JsonSerializer.Serialize(unauth.Value);
                Assert.DoesNotContain("WebhookToken", json, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Checkout__Greenn", json, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public async Task Kiwify_route_uses_Kiwify_adapter_and_Greenn_route_uses_Greenn_adapter()
        {
            var (ctrl, h) = BuildController();
            using (h)
            {
                // Greenn route
                ctrl.ControllerContext = new ControllerContext
                {
                    HttpContext = BuildGreennHttpContext(
                        GreennFixtures.LoadBytes(GreennFixtures.Pix04ContractPaid),
                        CheckoutTestHarness.DefaultGreennSecret,
                        isHttps: true)
                };
                Assert.IsType<OkObjectResult>(await ctrl.WebhookGreenn(CancellationToken.None));

                // Kiwify route
                var kiwBody = Encoding.UTF8.GetBytes("{\"order_id\":\"kiw-route-1\",\"webhook_event_type\":\"order_approved\",\"order_status\":\"paid\"}");
                var sig = KiwifyGatewayAdapter.ComputeSignatureHex(kiwBody, CheckoutTestHarness.DefaultSecret);
                var kiwCtx = new DefaultHttpContext();
                kiwCtx.Request.Method = HttpMethods.Post;
                kiwCtx.Request.ContentType = "application/json";
                kiwCtx.Request.Body = new MemoryStream(kiwBody);
                kiwCtx.Request.ContentLength = kiwBody.Length;
                kiwCtx.Request.QueryString = new QueryString($"?signature={sig}");
                ctrl.ControllerContext = new ControllerContext { HttpContext = kiwCtx };
                Assert.IsType<OkObjectResult>(await ctrl.Webhook(CancellationToken.None));

                var gateways = h.Db.CheckoutAuditEvents.Select(a => a.Gateway).OrderBy(g => g).ToArray();
                Assert.Equal(new[] { "Greenn", "Kiwify" }, gateways);
            }
        }
    }
}
