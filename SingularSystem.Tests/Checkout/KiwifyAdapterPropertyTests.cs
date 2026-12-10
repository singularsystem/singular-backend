using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Http;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    public sealed class KiwifyAdapterPropertyTests
    {
        private const string TestSecret = "kiwify-token-de-teste";

        /// <summary>
        /// Teste de aceitação do vetor oficial do Kiwify.
        /// Fonte oficial revalidada em: https://docs.kiwify.com.br/api-reference/webhooks/receiving
        /// Token: kiwify-token-de-teste
        /// Corpo: {"order_id":"9b1c2d3e-0000-4000-8000-000000000001","order_status":"paid","webhook_event_type":"order_approved"}
        /// signature: bf18f352a4f981b91dfa3f6d8742a81080ab8c86
        /// </summary>
        [Fact]
        public void Official_kiwify_test_vector_is_accepted_with_hmac_sha1()
        {
            const string officialBody =
                "{\"order_id\":\"9b1c2d3e-0000-4000-8000-000000000001\",\"order_status\":\"paid\",\"webhook_event_type\":\"order_approved\"}";
            const string officialSignature = "bf18f352a4f981b91dfa3f6d8742a81080ab8c86";

            var adapter = new KiwifyGatewayAdapter(new KiwifyCheckoutOptions
            {
                WebhookToken = TestSecret,
                SignatureParam = "signature",
                HmacAlgorithm = "SHA1"
            });

            var rawBytes = Encoding.UTF8.GetBytes(officialBody);
            var httpContext = new DefaultHttpContext();
            httpContext.Request.QueryString = new QueryString($"?signature={officialSignature}");

            Assert.Equal(officialSignature, KiwifyGatewayAdapter.ComputeSignatureHex(rawBytes, TestSecret, useSha256: false));
            Assert.True(adapter.ValidateSignature(rawBytes, httpContext.Request));

            var parsed = adapter.Parse(rawBytes);
            Assert.Equal("Kiwify", parsed.Gateway);
            Assert.Equal("9b1c2d3e-0000-4000-8000-000000000001", parsed.ExternalOrderId);
            Assert.Equal(CheckoutEventType.OrderApproved, parsed.EventType);
            Assert.Equal("paid", parsed.OrderStatus);
        }

        [Fact]
        public void Adapter_supports_configurable_query_param_and_sha256_algorithm()
        {
            var body = Encoding.UTF8.GetBytes("{\"order_id\":\"ord-256\",\"webhook_event_type\":\"order_approved\"}");
            var expected = KiwifyGatewayAdapter.ComputeSignatureHex(body, "custom-secret-256", useSha256: true);
            Assert.Equal(64, expected.Length);

            var adapter = new KiwifyGatewayAdapter(new KiwifyCheckoutOptions
            {
                WebhookToken = "custom-secret-256",
                SignatureParam = "sig_v2",
                HmacAlgorithm = "SHA256"
            });

            var ctx = new DefaultHttpContext();
            ctx.Request.QueryString = new QueryString($"?sig_v2={expected}");
            Assert.True(adapter.ValidateSignature(body, ctx.Request));

            // 40-char SHA1 signature must be rejected when SHA256 is configured
            var sha1Sig = KiwifyGatewayAdapter.ComputeSignatureHex(body, "custom-secret-256", useSha256: false);
            ctx.Request.QueryString = new QueryString($"?sig_v2={sha1Sig}");
            Assert.False(adapter.ValidateSignature(body, ctx.Request));
        }

        [Fact]
        public void Parse_extracts_all_kiwify_fields_and_unknown_event_types()
        {
            var adapter = new KiwifyGatewayAdapter(new KiwifyCheckoutOptions { WebhookToken = TestSecret });

            var json = """
            {
              "order_id": "ord-999",
              "webhook_event_type": "order_approved",
              "order_status": "paid",
              "Customer": {
                "email": "cliente@exemplo.com",
                "full_name": "Maria Clara Souza"
              },
              "Product": {
                "product_id": "kiwify-plan-empresa",
                "max_users": 12
              }
            }
            """;

            var ev = adapter.Parse(Encoding.UTF8.GetBytes(json));
            Assert.Equal("ord-999", ev.ExternalOrderId);
            Assert.Equal(CheckoutEventType.OrderApproved, ev.EventType);
            Assert.Equal("cliente@exemplo.com", ev.BuyerEmail);
            Assert.Equal("Maria Clara Souza", ev.BuyerName);
            Assert.Equal("kiwify-plan-empresa", ev.ProductId);
            Assert.Equal(12, ev.MaxUsers);

            var unknownJson = """{"order_id":"ord-pix","webhook_event_type":"pix_created","order_status":"waiting_payment"}""";
            var unknownEv = adapter.Parse(Encoding.UTF8.GetBytes(unknownJson));
            Assert.Equal(CheckoutEventType.Unknown, unknownEv.EventType);
            Assert.Equal("pix_created", unknownEv.RawEventType);

            Assert.ThrowsAny<JsonException>(() => adapter.Parse(Encoding.UTF8.GetBytes("{not-valid-json")));
        }

        public enum InvalidSignatureMode
        {
            Absent,
            Empty,
            ShortHex,
            LongHex,
            NonHexMalformed,
            UppercaseValidHex,
            WrongSecret,
            WrongSecretEmptyConfig
        }

        public sealed record InvalidHmacCase(string OrderId, string Email, string EventType, InvalidSignatureMode Mode);

        public static class InvalidHmacCaseArb
        {
            public static Arbitrary<InvalidHmacCase> Arbitrary()
            {
                var orderGen = Gen.Elements("ord-1", "9b1c2d3e-0000-4000-8000-000000000001", "kw-778899", "order-abc-123");
                var emailGen = Gen.Elements("a@b.com", "maria.silva@escola.edu.br", "clinica@singularsystem.com.br");
                var eventGen = Gen.Elements("order_approved", "order_refunded", "chargeback", "subscription_canceled", "subscription_renewed");
                var modeGen = Gen.Elements(Enum.GetValues<InvalidSignatureMode>());

                return (from o in orderGen
                        from e in emailGen
                        from ev in eventGen
                        from m in modeGen
                        select new InvalidHmacCase(o, e, ev, m)).ToArbitrary();
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 1: Rejeição HMAC com efeito zero
        // Validates: Requirements 1.6, 2.2, 2.5
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(InvalidHmacCaseArb) })]
        public Property Invalid_hmac_is_always_rejected(InvalidHmacCase c)
        {
            var bodyStr = JsonSerializer.Serialize(new
            {
                order_id = c.OrderId,
                webhook_event_type = c.EventType,
                order_status = "paid",
                Customer = new { email = c.Email }
            });
            var body = Encoding.UTF8.GetBytes(bodyStr);

            var configuredSecret = c.Mode == InvalidSignatureMode.WrongSecretEmptyConfig ? "" : TestSecret;
            var adapter = new KiwifyGatewayAdapter(new KiwifyCheckoutOptions
            {
                WebhookToken = configuredSecret,
                SignatureParam = "signature",
                HmacAlgorithm = "SHA1"
            });

            var validHex = KiwifyGatewayAdapter.ComputeSignatureHex(body, TestSecret, useSha256: false);
            string? provided = c.Mode switch
            {
                InvalidSignatureMode.Absent => null,
                InvalidSignatureMode.Empty => "",
                InvalidSignatureMode.ShortHex => validHex[..20],
                InvalidSignatureMode.LongHex => validHex + "00",
                InvalidSignatureMode.NonHexMalformed => new string('z', 40),
                InvalidSignatureMode.UppercaseValidHex => validHex.ToUpperInvariant(),
                InvalidSignatureMode.WrongSecret => KiwifyGatewayAdapter.ComputeSignatureHex(body, "wrong-secret-key", useSha256: false),
                InvalidSignatureMode.WrongSecretEmptyConfig => validHex,
                _ => null
            };

            var ctx = new DefaultHttpContext();
            if (provided is not null)
            {
                ctx.Request.QueryString = new QueryString($"?signature={Uri.EscapeDataString(provided)}");
            }

            var accepted = adapter.ValidateSignature(body, ctx.Request);
            return (!accepted).ToProperty().Label($"Mode={c.Mode} should always be rejected.");
        }

        public enum TamperKind
        {
            FlipSingleByte,
            AppendTrailingSpace,
            ChangeLineEnding,
            TruncateOneByte,
            PrependWhitespace
        }

        public sealed record TamperCase(string PayloadText, int PositionSeed, TamperKind Kind);

        public static class TamperCaseArb
        {
            public static Arbitrary<TamperCase> Arbitrary()
            {
                var bodyGen = from orderNum in Gen.Choose(1, 999999)
                              from ev in Gen.Elements("order_approved", "order_refunded", "chargeback", "subscription_renewed")
                              from prod in Gen.Elements("kiwify-plan-standard", "kiwify-plan-golden", "kiwify-plan-empresa")
                              select $"{{\"order_id\":\"ord-{orderNum}\",\n\"webhook_event_type\":\"{ev}\",\n\"product_id\":\"{prod}\"}}";

                var posGen = Gen.Choose(0, 500);
                var kindGen = Gen.Elements(Enum.GetValues<TamperKind>());

                return (from b in bodyGen
                        from p in posGen
                        from k in kindGen
                        select new TamperCase(b, p, k)).ToArbitrary();
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 2: Tamper de um byte rejeita
        // Validates: Requirements 2.1, 2.4
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(TamperCaseArb) })]
        public Property Single_byte_tamper_always_invalidates_signature(TamperCase c)
        {
            var adapter = new KiwifyGatewayAdapter(new KiwifyCheckoutOptions
            {
                WebhookToken = TestSecret,
                SignatureParam = "signature",
                HmacAlgorithm = "SHA1"
            });

            var originalBytes = Encoding.UTF8.GetBytes(c.PayloadText);
            var validSig = KiwifyGatewayAdapter.ComputeSignatureHex(originalBytes, TestSecret, useSha256: false);

            // Sanity: original passes
            var validCtx = new DefaultHttpContext();
            validCtx.Request.QueryString = new QueryString($"?signature={validSig}");
            if (!adapter.ValidateSignature(originalBytes, validCtx.Request))
            {
                return false.ToProperty().Label("Original untampered payload unexpectedly failed validation.");
            }

            byte[] tamperedBytes = c.Kind switch
            {
                TamperKind.FlipSingleByte => FlipByte(originalBytes, c.PositionSeed % originalBytes.Length),
                TamperKind.AppendTrailingSpace => Encoding.UTF8.GetBytes(c.PayloadText + " "),
                TamperKind.ChangeLineEnding => Encoding.UTF8.GetBytes(c.PayloadText.Replace("\n", "\r\n")),
                TamperKind.TruncateOneByte => originalBytes[..^1],
                TamperKind.PrependWhitespace => Encoding.UTF8.GetBytes(" " + c.PayloadText),
                _ => FlipByte(originalBytes, 0)
            };

            var tamperedCtx = new DefaultHttpContext();
            tamperedCtx.Request.QueryString = new QueryString($"?signature={validSig}");
            var accepted = adapter.ValidateSignature(tamperedBytes, tamperedCtx.Request);

            return (!accepted).ToProperty().Label($"TamperKind={c.Kind} should be rejected.");
        }

        private static byte[] FlipByte(byte[] source, int index)
        {
            var copy = (byte[])source.Clone();
            copy[index] = (byte)(copy[index] ^ 0x01);
            return copy;
        }
    }
}
