using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using SingularSystem.Configuration;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 2.4: Testes de validação condicional de boot em <see cref="CheckoutStartupValidator"/>
    /// (Req 8.10, 8.11, 8.12, 8.13, 8.14).
    /// </summary>
    public sealed class CheckoutStartupValidatorTests
    {
        [Fact]
        public void Kiwify_disabled_without_token_and_Greenn_enabled_with_token_succeeds()
        {
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Checkout:Kiwify:Enabled"] = "false",
                    ["Checkout:Greenn:Enabled"] = "true",
                    ["Checkout:Greenn:WebhookToken"] = "greenn-secret-super-long-token-2026"
                })
                .Build();

            var valid = CheckoutStartupValidator.TryValidate(cfg, out var error);

            Assert.True(valid, error);
            Assert.Null(error);
        }

        [Fact]
        public void Greenn_disabled_without_token_and_Kiwify_enabled_with_token_succeeds()
        {
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Checkout:Kiwify:Enabled"] = "true",
                    ["Checkout:Kiwify:WebhookToken"] = "kiwify-secret-super-long-token-2026",
                    ["Checkout:Greenn:Enabled"] = "false"
                })
                .Build();

            var valid = CheckoutStartupValidator.TryValidate(cfg, out var error);

            Assert.True(valid, error);
            Assert.Null(error);
        }

        [Fact]
        public void Greenn_enabled_without_token_fails_citing_only_key_and_never_secret_value()
        {
            const string kiwifySecret = "KIWIFY_SUPER_SECRET_VALUE_987654321";
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Checkout:Kiwify:Enabled"] = "true",
                    ["Checkout:Kiwify:WebhookToken"] = kiwifySecret,
                    ["Checkout:Greenn:Enabled"] = "true",
                    ["Checkout:Greenn:WebhookToken"] = ""
                })
                .Build();

            var valid = CheckoutStartupValidator.TryValidate(cfg, out var error);

            Assert.False(valid);
            Assert.NotNull(error);
            Assert.Contains("Checkout:Greenn:WebhookToken", error);
            Assert.DoesNotContain(kiwifySecret, error);
        }

        [Fact]
        public void Both_gateways_disabled_fails_without_leaking_any_secret()
        {
            const string kiwifySecret = "KIWIFY_SECRET_LEAK_GUARD_111";
            const string greennSecret = "GREENN_SECRET_LEAK_GUARD_222";
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Checkout:Kiwify:Enabled"] = "false",
                    ["Checkout:Kiwify:WebhookToken"] = kiwifySecret,
                    ["Checkout:Greenn:Enabled"] = "false",
                    ["Checkout:Greenn:WebhookToken"] = greennSecret
                })
                .Build();

            var valid = CheckoutStartupValidator.TryValidate(cfg, out var error);

            Assert.False(valid);
            Assert.NotNull(error);
            Assert.DoesNotContain(kiwifySecret, error);
            Assert.DoesNotContain(greennSecret, error);
        }

        [Fact]
        public void Both_gateways_enabled_by_default_require_both_tokens()
        {
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>())
                .Build();

            var result = new ConfigValidationResult();
            CheckoutStartupValidator.AppendErrors(cfg, result);

            Assert.False(result.IsValid);
            Assert.Contains("Checkout:Kiwify:WebhookToken", result.MissingOrInvalidKeys);
            Assert.Contains("Checkout:Greenn:WebhookToken", result.MissingOrInvalidKeys);
        }
    }
}
