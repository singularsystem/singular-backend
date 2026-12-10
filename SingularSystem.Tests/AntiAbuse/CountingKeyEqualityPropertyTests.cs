using System;
using System.Collections.Generic;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Services.TrialQuota;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class CountingKeyEqualityPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 8: Igualdade da Chave_Contagem_PDF por caminho normalizado
        // Validates: Requirements 1.18, 1.19
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(CountingKeyCaseArb) })]
        public Property Counting_keys_match_iff_normalized_document_or_list_parameters_match(CountingKeyCase testCase)
        {
            // 1. Documentos oficiais: {documentId}/pdf e {documentId}/download compartilham a mesma chave (case-insensitive)
            var docPdfKey = CountingKeyBuilder.NormalizeDocumentKey(testCase.DocId.ToString("D").ToUpperInvariant());
            var docDownloadKey = CountingKeyBuilder.NormalizeDocumentKey("  " + testCase.DocId.ToString("D").ToLowerInvariant() + " ");
            if (docPdfKey != docDownloadKey || CountingKeyBuilder.ComputeHash(docPdfKey) != CountingKeyBuilder.ComputeHash(docDownloadKey))
            {
                return false.ToProperty().Label("Chaves de pdf e download para o mesmo documentId divergiram.");
            }

            // 2. Listas gerenciais: ordem ignorada, caixa ignorada, trim, vazio == ausente
            var keyA = CountingKeyBuilder.NormalizeManagementListKey(testCase.ListTypeA, testCase.ParamsA);
            var keyB = CountingKeyBuilder.NormalizeManagementListKey(testCase.ListTypeB, testCase.ParamsB);

            var expectedEqual = ReferenceNormalizedListEquals(
                testCase.ListTypeA, testCase.ParamsA,
                testCase.ListTypeB, testCase.ParamsB);

            var actualEqual = keyA == keyB;
            var hashEqual = CountingKeyBuilder.ComputeHash(keyA) == CountingKeyBuilder.ComputeHash(keyB);

            return (actualEqual == expectedEqual && hashEqual == expectedEqual).ToProperty()
                .Label($"keyA='{keyA}', keyB='{keyB}', expectedEqual={expectedEqual}");
        }

        private static bool ReferenceNormalizedListEquals(
            string typeA,
            Dictionary<string, string?> paramsA,
            string typeB,
            Dictionary<string, string?> paramsB)
        {
            if (!string.Equals(typeA.Trim(), typeB.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;

            var normA = paramsA
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                .ToDictionary(kv => kv.Key.Trim().ToLowerInvariant(), kv => kv.Value!.Trim().ToLowerInvariant());

            var normB = paramsB
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                .ToDictionary(kv => kv.Key.Trim().ToLowerInvariant(), kv => kv.Value!.Trim().ToLowerInvariant());

            return normA.Count == normB.Count &&
                   normA.All(kv => normB.TryGetValue(kv.Key, out var v) && v == kv.Value);
        }

        public sealed record CountingKeyCase(
            Guid DocId,
            string ListTypeA,
            Dictionary<string, string?> ParamsA,
            string ListTypeB,
            Dictionary<string, string?> ParamsB);

        public static class CountingKeyCaseArb
        {
            public static Arbitrary<CountingKeyCase> Arbitrary()
            {
                var listTypes = new[] { "students", "reports-aee", "case-studies-tracking", "biopsychosocial-tracking" };
                var states = new[] { "", "  ", "SP", " sp ", "RJ", null };
                var cities = new[] { "", "Campinas", "  campinas  ", "Santos", null };

                var gen = from sameSemantic in Arb.Default.Bool().Generator
                          from listType in Gen.Elements(listTypes)
                          from otherListType in Gen.Elements(listTypes)
                          from st in Gen.Elements(states)
                          from ct in Gen.Elements(cities)
                          from st2 in Gen.Elements(states)
                          let pA = new Dictionary<string, string?>
                          {
                              ["State"] = st,
                              ["city"] = ct,
                              ["emptyFilter"] = ""
                          }
                          let pB = sameSemantic
                              ? new Dictionary<string, string?>
                              {
                                  ["CITY"] = ct?.ToUpperInvariant() is string c ? $" {c} " : null,
                                  ["state"] = st?.ToLowerInvariant()
                              }
                              : new Dictionary<string, string?>
                              {
                                  ["state"] = st2,
                                  ["city"] = ct,
                                  ["serie"] = "5ano"
                              }
                          select new CountingKeyCase(
                              Guid.NewGuid(),
                              listType,
                              pA,
                              sameSemantic ? listType.ToUpperInvariant() : otherListType,
                              pB);

                return gen.ToArbitrary();
            }
        }
    }
}
