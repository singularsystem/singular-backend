using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Services;

namespace SingularSystem.Tests.Admin
{
    public sealed class AuditRedactionPropertyTests
    {
        private static readonly string[] SensitiveKeys =
        {
            "password",
            "Password",
            "PASSWORD",
            "passwordHash",
            "PasswordHash",
            "token",
            "TOKEN",
            "securityStamp",
            "SecurityStamp",
            "firstAccessToken",
            "FirstAccessToken"
        };

        private static readonly string[] SafeKeys = { "planType", "status", "quotaDocuments", "maxUsers", "note" };

        private static bool ContainsAnySensitiveKey(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                foreach (var kvp in obj)
                {
                    if (kvp.Key.Equals("password", StringComparison.OrdinalIgnoreCase) ||
                        kvp.Key.Equals("passwordhash", StringComparison.OrdinalIgnoreCase) ||
                        kvp.Key.Equals("token", StringComparison.OrdinalIgnoreCase) ||
                        kvp.Key.Equals("securitystamp", StringComparison.OrdinalIgnoreCase) ||
                        kvp.Key.Equals("firstaccesstoken", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (ContainsAnySensitiveKey(kvp.Value))
                    {
                        return true;
                    }
                }
            }
            else if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (ContainsAnySensitiveKey(item))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // Feature: modulo-5-painel-admin-plataforma, Property 13: Nenhum campo sensível aparece na auditoria
        // Validates: Requirements 11.6
        [Property(MaxTest = 100)]
        public Property RedactSensitiveFields_removes_sensitive_keys_at_arbitrary_depth(
            PositiveInt depthSeed,
            PositiveInt keySeed,
            NonEmptyString secretVal)
        {
            var depth = (depthSeed.Get % 5) + 1;
            var sensitiveKey = SensitiveKeys[keySeed.Get % SensitiveKeys.Length];
            var safeKey = SafeKeys[keySeed.Get % SafeKeys.Length];

            // Build nested object/array payload containing sensitive key at root, intermediate array, and leaf depth
            var leaf = new JsonObject
            {
                [sensitiveKey] = secretVal.Get,
                [safeKey] = "valor-seguro"
            };

            JsonNode current = new JsonArray { leaf, new JsonObject { [sensitiveKey.ToUpperInvariant()] = "nested-secret" } };
            for (var i = 0; i < depth; i++)
            {
                current = new JsonObject
                {
                    [$"level_{i}"] = current,
                    [SensitiveKeys[(keySeed.Get + i) % SensitiveKeys.Length]] = "secret-level"
                };
            }

            var root = new JsonObject
            {
                [sensitiveKey] = "root-secret",
                ["safeRoot"] = "ok",
                ["nested"] = current
            };

            var serialized = AdminAuditService.SerializeAndRedact(root);
            if (serialized is null)
            {
                return false.ToProperty().Label("serialized was null");
            }

            var parsed = JsonNode.Parse(serialized);
            var hasSensitive = ContainsAnySensitiveKey(parsed);
            var safePreserved = parsed?["safeRoot"]?.GetValue<string>() == "ok";

            return (!hasSensitive && safePreserved).ToProperty()
                .Label($"depth={depth}, key={sensitiveKey}, hasSensitive={hasSensitive}");
        }
    }
}
