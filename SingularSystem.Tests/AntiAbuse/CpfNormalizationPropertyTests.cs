using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Services.Antifraud;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class CpfNormalizationPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 12: Normalização do CPF mantém apenas dígitos e é idempotente
        // Validates: Requirements 3.1
        [Property(MaxTest = 100)]
        public Property NormalizeCpf_keeps_only_ascii_digits_and_is_idempotent(string? raw)
        {
            var normalized = BuyerIdentityNormalizer.NormalizeCpf(raw);
            var normalizedAgain = BuyerIdentityNormalizer.NormalizeCpf(normalized);

            var onlyAsciiDigits = normalized.All(c => c >= '0' && c <= '9');
            var expectedDigits = raw is null
                ? string.Empty
                : new string(raw.Where(c => c >= '0' && c <= '9').ToArray());

            var matchesExpected = normalized == expectedDigits;
            var idempotent = normalized == normalizedAgain;

            return (onlyAsciiDigits && matchesExpected && idempotent).ToProperty()
                .Label($"raw='{raw}', normalized='{normalized}', expected='{expectedDigits}'");
        }
    }
}
