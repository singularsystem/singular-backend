using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Security;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class CheckoutAuditAllowlistPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 31: A Lista_Campos_Permitidos é a única fonte de campos visíveis, preserva estrutura JSON e mascara e-mails permitidos
        // Validates: Requirements 12.1, 12.2, 12.4, 12.5, 12.6
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(AllowlistPayloadCaseArb) })]
        public Property ApplyAllowlist_exposes_only_allowed_full_paths_keeps_valid_json_and_masks_emails(
            AllowlistPayloadCase testCase)
        {
            var output = CheckoutAuditFieldAllowlist.ApplyAllowlist(testCase.RawJson);

            // Sempre JSON sintaticamente válido
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(output);
            }
            catch (JsonException ex)
            {
                return false.ToProperty().Label($"Saída não é JSON válido: {ex.Message}");
            }

            if (parsed is not JsonObject rootObj)
            {
                return false.ToProperty().Label("Raiz esperada como JsonObject.");
            }

            // Verifica que TODOS os caminhos folhas presentes na saída estão na AllowedPaths
            var leafPaths = new List<(string Path, string? Value)>();
            CollectLeafPaths(rootObj, string.Empty, leafPaths);

            foreach (var (path, val) in leafPaths)
            {
                if (!CheckoutAuditFieldAllowlist.AllowedPaths.Contains(path))
                {
                    return false.ToProperty().Label($"Caminho não permitido apareceu na saída: '{path}'");
                }
            }

            // Nenhum segredo/PII de campos fora da allowlist aparece na saída
            foreach (var forbiddenValue in testCase.ForbiddenValues)
            {
                if (output.Contains(forbiddenValue, StringComparison.OrdinalIgnoreCase))
                {
                    return false.ToProperty().Label($"Valor proibido '{forbiddenValue}' vazou na saída: {output}");
                }
            }

            // E-mail dentro de campo permitido é mascarado (não aparece em texto claro)
            if (testCase.EmailInAllowedField is not null)
            {
                var expectedMask = CheckoutPiiMasker.MaskEmail(testCase.EmailInAllowedField);
                if (output.Contains(testCase.EmailInAllowedField, StringComparison.OrdinalIgnoreCase) ||
                    !output.Contains(expectedMask, StringComparison.Ordinal))
                {
                    return false.ToProperty().Label($"E-mail em campo permitido não foi mascarado: {output}");
                }
            }

            // Payload não-JSON devolve exatamente "[REDACTED]"
            var nonJsonOut = CheckoutAuditFieldAllowlist.ApplyAllowlist("nao e json " + testCase.ForbiddenValues[0]);
            if (nonJsonOut != "[REDACTED]")
            {
                return false.ToProperty().Label($"Payload não-JSON deveria devolver '[REDACTED]', obteve '{nonJsonOut}'");
            }

            return true.ToProperty();
        }

        private static void CollectLeafPaths(JsonObject obj, string prefix, List<(string Path, string? Value)> acc)
        {
            foreach (var kvp in obj)
            {
                var path = string.IsNullOrEmpty(prefix) ? kvp.Key : $"{prefix}.{kvp.Key}";
                if (kvp.Value is JsonObject child)
                {
                    CollectLeafPaths(child, path, acc);
                }
                else if (kvp.Value is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        if (item is JsonObject itemObj)
                            CollectLeafPaths(itemObj, path, acc);
                        else
                            acc.Add((path, item?.ToJsonString()));
                    }
                }
                else
                {
                    acc.Add((path, kvp.Value?.ToJsonString()));
                }
            }
        }

        public sealed record AllowlistPayloadCase(
            string RawJson,
            string[] ForbiddenValues,
            string? EmailInAllowedField);

        public static class AllowlistPayloadCaseArb
        {
            private static readonly char[] Alpha = "abcdefghijklmnopqrstuvwxyz".ToCharArray();

            public static Arbitrary<AllowlistPayloadCase> Arbitrary()
            {
                var tokenGen = from len in Gen.Choose(6, 12)
                               from chars in Gen.ArrayOf(len, Gen.Elements(Alpha))
                               select new string(chars);

                var gen = from orderId in tokenGen
                          from secretField in tokenGen
                          from secretVal in tokenGen
                          from custEmail in tokenGen
                          from putEmailInProductName in Arb.Default.Bool().Generator
                          let fullCustEmail = $"{custEmail}@privado.com.br"
                          let emailInAllowed = putEmailInProductName ? $"suporte.{orderId}@singular.com.br" : null
                          let productName = emailInAllowed is not null ? $"Plano {emailInAllowed}" : "Singular Standard"
                          let payload = new Dictionary<string, object?>
                          {
                              ["order_id"] = orderId,
                              ["order_status"] = "paid",
                              ["webhook_event_type"] = "order_approved",
                              ["Product"] = new Dictionary<string, object?>
                              {
                                  ["product_id"] = "prod-std",
                                  ["product_name"] = productName,
                                  ["secret_nested"] = $"nested_{secretVal}"
                              },
                              ["Customer"] = new Dictionary<string, object?>
                              {
                                  ["email"] = fullCustEmail,
                                  ["CPF"] = "12345678909",
                                  ["ip"] = "200.10.20.30",
                                  ["name"] = $"NomePrivado_{secretVal}" // mesmo nome final de Subscription.plan.name, mas caminho proibido!
                              },
                              ["commissioned_stores"] = new[]
                              {
                                  new Dictionary<string, object?> { ["email"] = $"loja.{secretVal}@kiwify.com", ["name"] = $"Loja_{secretVal}" }
                              },
                              [$"campo_futuro_{secretField}"] = $"futuro_{secretVal}"
                          }
                          select new AllowlistPayloadCase(
                              JsonSerializer.Serialize(payload),
                              new[] { fullCustEmail, "12345678909", "200.10.20.30", $"nested_{secretVal}", $"NomePrivado_{secretVal}", $"futuro_{secretVal}", $"loja.{secretVal}@kiwify.com" },
                              emailInAllowed);

                return gen.ToArbitrary();
            }
        }
    }
}
