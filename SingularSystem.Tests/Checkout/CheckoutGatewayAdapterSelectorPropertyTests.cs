using System;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 5.2: Property 11 — O Seletor_Adapter resolve por nome de gateway sem diferenciar maiúsculas de minúsculas.
    /// Validates: Requirements 5.1, 13.9
    /// </summary>
    public sealed class CheckoutGatewayAdapterSelectorPropertyTests
    {
        private static CheckoutGatewayAdapterSelector CreateSelector() =>
            new(new ICheckoutGatewayAdapter[]
            {
                new KiwifyGatewayAdapter(new KiwifyCheckoutOptions { WebhookToken = "kiw-tok" }),
                new GreennGatewayAdapter(new GreennCheckoutOptions { WebhookToken = "grn-tok" })
            });

        // Feature: migracao-gateway-greenn, Property 11: O Seletor_Adapter resolve por nome de gateway sem diferenciar maiúsculas de minúsculas
        // Validates: Requirements 5.1
        [Property(MaxTest = 100)]
        public Property TryResolve_matches_registered_gateways_case_insensitively_and_returns_null_for_unknown(
            bool useGreenn,
            bool[] caseBits,
            NonEmptyString unknownRaw)
        {
            var selector = CreateSelector();
            var canonical = useGreenn ? "Greenn" : "Kiwify";

            var varied = new string(canonical.Select((ch, i) =>
            {
                var upper = i < caseBits.Length && caseBits[i];
                return upper ? char.ToUpperInvariant(ch) : char.ToLowerInvariant(ch);
            }).ToArray());

            var resolved = selector.TryResolve(varied);
            var resolvedOk = resolved is not null && resolved.GatewayName == canonical;

            var unknown = unknownRaw.Get.Trim();
            if (string.Equals(unknown, "Kiwify", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(unknown, "Greenn", StringComparison.OrdinalIgnoreCase))
            {
                unknown += "_unknown";
            }

            var unknownIsNull = selector.TryResolve(unknown) is null;

            return (resolvedOk && unknownIsNull).ToProperty()
                .Label($"varied='{varied}' resolved={resolved?.GatewayName ?? "<null>"} unknown='{unknown}'");
        }

        [Fact]
        public void Selector_resolves_Kiwify_Greenn_mixed_case_and_returns_null_for_unknown()
        {
            var selector = CreateSelector();

            Assert.Equal("Kiwify", selector.TryResolve("Kiwify")?.GatewayName);
            Assert.Equal("Kiwify", selector.TryResolve("kIwIfY")?.GatewayName);
            Assert.Equal("Greenn", selector.TryResolve("Greenn")?.GatewayName);
            Assert.Equal("Greenn", selector.TryResolve("GREENN")?.GatewayName);
            Assert.Null(selector.TryResolve("Hotmart"));
            Assert.Null(selector.TryResolve(""));
            Assert.Null(selector.TryResolve(null));

            Assert.Equal("Greenn", selector.ResolveForRoute("Greenn").GatewayName);
            Assert.Throws<InvalidOperationException>(() => selector.ResolveForRoute("Stripe"));
        }
    }
}
