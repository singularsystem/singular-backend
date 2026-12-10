using System;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Models.Entities;
using SingularSystem.Services.TrialQuota;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class TrialQuotaMessagePropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 10: Conteúdo e tamanho da Mensagem_Cota_Inicial
        // Validates: Requirements 2.2
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(MessageInputArb) })]
        public Property Initial_quota_message_is_portuguese_under_300_chars_and_includes_limit_type_and_8th_day(MessageInput input)
        {
            var msg = TrialQuotaMessageBuilder.Build(input.OpType, input.Limit);
            var expectedType = input.OpType == TrialOperationType.Ia ? "IA" : "PDF";

            var withinLength = msg.Length > 0 && msg.Length <= 300;
            var hasLimit = msg.Contains(input.Limit.ToString(), StringComparison.Ordinal);
            var hasType = msg.Contains(expectedType, StringComparison.Ordinal);
            var hasEighthDay = msg.Contains("8º dia", StringComparison.OrdinalIgnoreCase);
            var hasPlanRelease = msg.Contains("limite normal", StringComparison.OrdinalIgnoreCase);

            return (withinLength && hasLimit && hasType && hasEighthDay && hasPlanRelease).ToProperty()
                .Label($"len={msg.Length}, msg='{msg}'");
        }

        public sealed record MessageInput(TrialOperationType OpType, int Limit);

        public static class MessageInputArb
        {
            public static Arbitrary<MessageInput> Arbitrary()
            {
                var gen = from op in Gen.Elements(TrialOperationType.Ia, TrialOperationType.Pdf)
                          from limit in Gen.Choose(1, 50)
                          select new MessageInput(op, limit);
                return gen.ToArbitrary();
            }
        }
    }
}
