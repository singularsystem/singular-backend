using System;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Security;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class CpfLogMaskingPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 16: Mascaramento de CPF em textos de log nunca revela mais de 2 dígitos
        // Validates: Requirements 3.7, 7.5
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(CpfLogCaseArb) })]
        public Property SanitizeForLog_never_reveals_more_than_two_consecutive_digits_of_cpf(CpfLogCase testCase)
        {
            var sanitized = CheckoutPiiMasker.SanitizeForLog(testCase.RawLogText);

            // Verifica cada substring de 3 dígitos consecutivos da sequência original de 11 dígitos do CPF
            for (var i = 0; i <= testCase.CpfDigits.Length - 3; i++)
            {
                var triple = testCase.CpfDigits.Substring(i, 3);
                if (sanitized.Contains(triple, StringComparison.Ordinal))
                {
                    return false.ToProperty()
                        .Label($"Trinca '{triple}' do CPF '{testCase.CpfDigits}' vazou no log sanitizado: '{sanitized}'");
                }
            }

            return true.ToProperty();
        }

        public sealed record CpfLogCase(string CpfDigits, string RawLogText);

        public static class CpfLogCaseArb
        {
            private static readonly char[] Digits = "0123456789".ToCharArray();

            public static Arbitrary<CpfLogCase> Arbitrary()
            {
                var cpfGen = from arr in Gen.ArrayOf(11, Gen.Elements(Digits))
                             select new string(arr);

                var gen = from cpf in cpfGen
                          from mode in Gen.Choose(0, 3)
                          let formatted = $"{cpf[..3]}.{cpf.Substring(3, 3)}.{cpf.Substring(6, 3)}-{cpf.Substring(9, 2)}"
                          let rawText = mode switch
                          {
                              0 => $"Erro ao processar comprador cpf={cpf} na fila",
                              1 => $"Evento recebido para documento {formatted} sem tenant",
                              2 => $"{{\"cpf\":\"{formatted}\",\"order\":\"ord-1\"}}",
                              _ => $"Payload livre contendo {cpf} no meio da mensagem"
                          }
                          select new CpfLogCase(cpf, rawText);

                return gen.ToArbitrary();
            }
        }
    }
}
