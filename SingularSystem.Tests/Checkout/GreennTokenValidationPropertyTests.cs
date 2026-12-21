using System;
using System.Text;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Http;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 3.2: Testes unitários e Property 1 de validação de token do <see cref="GreennGatewayAdapter"/>.
    /// Validates: Requirements 2.2, 2.3, 2.4, 2.6, 12.3, 13.1, 13.2
    /// </summary>
    public sealed class GreennTokenValidationPropertyTests
    {
        private static HttpRequest BuildRequestWithToken(string? headerValue)
        {
            var ctx = new DefaultHttpContext();
            if (headerValue is not null)
            {
                ctx.Request.Headers[GreennGatewayAdapter.WebhookTokenHeader] = headerValue;
            }

            return ctx.Request;
        }

        // Feature: migracao-gateway-greenn, Property 1: Validação de token em tempo constante
        // Validates: Requirements 2.2, 2.3, 2.4, 12.3
        [Property(MaxTest = 100)]
        public Property ValidateSignature_approves_if_and_only_if_header_matches_configured_token(
            NonEmptyString configuredRaw,
            string? providedRaw)
        {
            var configured = configuredRaw.Get.Trim();
            if (string.IsNullOrWhiteSpace(configured))
            {
                configured = "greenn-token-padrao-123";
            }

            var adapter = new GreennGatewayAdapter(new GreennCheckoutOptions { WebhookToken = configured });
            var body = Encoding.UTF8.GetBytes("{\"type\":\"sale\"}");

            // Caso 1: token exato sempre aprova
            var exactOk = adapter.ValidateSignature(body, BuildRequestWithToken(configured));

            // Caso 2: token fornecido arbitrário aprova se e somente se for idêntico
            var provided = providedRaw ?? string.Empty;
            var actualResult = adapter.ValidateSignature(body, BuildRequestWithToken(provided));
            var expectedResult = string.Equals(provided, configured, StringComparison.Ordinal);

            // Caso 3: token de mesmo tamanho com 1 caractere alterado sempre reprova
            var flippedFirst = (char)(configured[0] == 'a' ? 'b' : 'a');
            var sameLenWrong = flippedFirst + configured[1..];
            var sameLenRejected = !adapter.ValidateSignature(body, BuildRequestWithToken(sameLenWrong));

            // Caso 4: token de tamanho diferente sempre reprova
            var diffLenRejected = !adapter.ValidateSignature(body, BuildRequestWithToken(configured + "x"));

            return (exactOk && actualResult == expectedResult && sameLenRejected && diffLenRejected).ToProperty()
                .Label($"configured.Length={configured.Length} provided.Length={provided.Length}");
        }

        [Fact]
        public void ValidateSignature_approves_exact_token_and_rejects_absent_empty_same_length_and_different_length()
        {
            const string token = "greenn-prod-token-9f8e7d6c5b4a";
            var adapter = new GreennGatewayAdapter(new GreennCheckoutOptions { WebhookToken = token });
            var body = Encoding.UTF8.GetBytes("{invalid-json-not-parsed}");

            Assert.Equal("Greenn", adapter.GatewayName);
            Assert.True(adapter.IsSecretConfigured());

            // Token válido aprova (inclusive sem parsear o corpo)
            Assert.True(adapter.ValidateSignature(body, BuildRequestWithToken(token)));

            // Header ausente reprova
            Assert.False(adapter.ValidateSignature(body, BuildRequestWithToken(null)));

            // Header vazio reprova
            Assert.False(adapter.ValidateSignature(body, BuildRequestWithToken(string.Empty)));

            // Mesmo tamanho mas valor diferente reprova
            var sameLength = "X" + token[1..];
            Assert.Equal(token.Length, sameLength.Length);
            Assert.False(adapter.ValidateSignature(body, BuildRequestWithToken(sameLength)));

            // Tamanho diferente reprova
            Assert.False(adapter.ValidateSignature(body, BuildRequestWithToken(token + "0")));
            Assert.False(adapter.ValidateSignature(body, BuildRequestWithToken(token[..^1])));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void IsSecretConfigured_is_false_and_ValidateSignature_rejects_when_token_is_blank(string blankToken)
        {
            var adapter = new GreennGatewayAdapter(new GreennCheckoutOptions { WebhookToken = blankToken });
            Assert.False(adapter.IsSecretConfigured());
            Assert.False(adapter.ValidateSignature(Array.Empty<byte>(), BuildRequestWithToken(blankToken)));
            Assert.False(adapter.ValidateSignature(Array.Empty<byte>(), BuildRequestWithToken("anything")));
        }
    }
}
