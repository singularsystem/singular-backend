using System;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Services.Antifraud;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class EmailDomainExtractionPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 13: Extração do Domínio_Email é total e determinística
        // Validates: Requirements 3.2, 3.3, 3.9
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(EmailDomainInputArb) })]
        public Property ExtractEmailDomain_is_total_deterministic_and_matches_contract(string? rawEmail)
        {
            var first = BuyerIdentityNormalizer.ExtractEmailDomain(rawEmail);
            var second = BuyerIdentityNormalizer.ExtractEmailDomain(rawEmail);

            if (first != second)
            {
                return false.ToProperty().Label("Resultado não determinístico.");
            }

            // Referência independente
            string? expected = null;
            if (!string.IsNullOrWhiteSpace(rawEmail))
            {
                var trimmed = rawEmail.Trim();
                var parts = trimmed.Split('@');
                if (parts.Length == 2)
                {
                    var local = parts[0].Trim();
                    var domain = parts[1].Trim();
                    if (local.Length > 0 && domain.Length > 0)
                    {
                        var lower = domain.ToLowerInvariant();
                        expected = lower.Length <= 255 ? lower : lower[..255];
                    }
                }
            }

            var ok = first == expected && (first is null || first.Length <= 255);
            return ok.ToProperty().Label($"raw='{rawEmail}', actual='{first}', expected='{expected}'");
        }

        public static class EmailDomainInputArb
        {
            private static readonly char[] Chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.-_".ToCharArray();

            public static Arbitrary<string?> Arbitrary()
            {
                var validGen = from lLen in Gen.Choose(1, 12)
                               from lChars in Gen.ArrayOf(lLen, Gen.Elements(Chars))
                               from dLen in Gen.Choose(2, 20)
                               from dChars in Gen.ArrayOf(dLen, Gen.Elements(Chars))
                               from padL in Gen.Elements("", " ", "  ")
                               from padR in Gen.Elements("", " ", "\t")
                               select (string?)$"{padL}{new string(lChars)}@{new string(dChars)}{padR}";

                var longDomainGen = from extra in Gen.Choose(256, 310)
                                    select (string?)$"user@{new string('a', extra)}.com";

                var multiAtGen = Gen.Elements<string?>("a@b@c.com", "@@", "a@@b.com");
                var missingSideGen = Gen.Elements<string?>(null, "", "   ", "@dominio.com", "usuario@", "semarroba", " @ ");

                return Gen.OneOf(validGen, longDomainGen, multiAtGen, missingSideGen).ToArbitrary();
            }
        }
    }
}
