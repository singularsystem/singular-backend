using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Services.Antifraud;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class HashCpfPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 15: Hash_CPF é determinístico e tem formato fixo
        // Validates: Requirements 3.6
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(CpfAndSecretArb) })]
        public Property HashCpf_is_deterministic_64_lowercase_hex(CpfAndSecret input)
        {
            var h1 = HashCpfService.ComputeHmacHex(input.CpfDigits, input.Secret);
            var h2 = HashCpfService.ComputeHmacHex(input.CpfDigits, input.Secret);

            var is64Chars = h1.Length == 64;
            var isLowerHex = h1.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
            var deterministic = h1 == h2;
            var doesNotExposeCpf = !h1.Contains(input.CpfDigits);

            return (is64Chars && isLowerHex && deterministic && doesNotExposeCpf).ToProperty()
                .Label($"len={h1.Length}, lowerHex={isLowerHex}, deterministic={deterministic}");
        }

        public sealed record CpfAndSecret(string CpfDigits, string Secret);

        public static class CpfAndSecretArb
        {
            private static readonly char[] Digits = "0123456789".ToCharArray();
            private static readonly char[] SecretChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!@#$%_-".ToCharArray();

            public static Arbitrary<CpfAndSecret> Arbitrary()
            {
                var cpfGen = from arr in Gen.ArrayOf(11, Gen.Elements(Digits))
                             select new string(arr);

                var secretGen = from len in Gen.Choose(8, 48)
                                from arr in Gen.ArrayOf(len, Gen.Elements(SecretChars))
                                select new string(arr);

                var gen = from cpf in cpfGen
                          from secret in secretGen
                          select new CpfAndSecret(cpf, secret);

                return gen.ToArbitrary();
            }
        }
    }
}
