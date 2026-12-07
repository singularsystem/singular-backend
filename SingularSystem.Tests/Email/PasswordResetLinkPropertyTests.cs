using System;
using System.Net;
using System.Text.RegularExpressions;
using System.Web;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Configuration;
using SingularSystem.Jobs;
using SingularSystem.Services;

namespace SingularSystem.Tests.Email
{
    public sealed class PasswordResetLinkPropertyTests
    {
        public sealed record ResetLinkInput(string Token, string Email, string FrontendUrl);

        public static class ResetLinkInputArb
        {
            public static Arbitrary<ResetLinkInput> Arbitrary()
            {
                var tokenChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=-_";
                var tokenGen = from len in Gen.Choose(12, 96)
                               from chars in Gen.ArrayOf(len, Gen.Elements(tokenChars.ToCharArray()))
                               select new string(chars);

                var emailGen = from local in Gen.Elements("ana.silva", "prof+aee", "joao_123", "maria.clara", "user-test")
                               from suffix in Gen.Choose(1, 9999)
                               from domain in Gen.Elements("exemplo.com", "escola.edu.br", "clinica-saude.com.br")
                               select $"{local}+{suffix}@{domain}";

                var urlGen = Gen.Elements(
                    "https://app.singularsystem.com.br",
                    "https://app.singularsystem.com.br/",
                    "https://staging.singularsystem.com.br");

                return (from t in tokenGen
                        from e in emailGen
                        from u in urlGen
                        select new ResetLinkInput(t, e, u)).ToArbitrary();
            }
        }

        // Feature: modulo-4-frontend-checkout-primeiro-acesso, Property 22: Link de redefinição de senha é reversível
        // Validates: Requirements 17.1, 17.2
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ResetLinkInputArb) })]
        public Property Password_reset_link_in_rendered_email_roundtrips_token_and_email(ResetLinkInput input)
        {
            var service = new CheckoutEmailService(new CheckoutOptions
            {
                FrontendUrl = input.FrontendUrl,
                TokenLifetimeHours = 24
            });

            var rendered = service.Render(new CheckoutEmailDispatchRequest(
                Gateway: "Kiwify",
                ExternalOrderId: "pwreset-test",
                EmailType: CheckoutEmailType.PasswordReset,
                RecipientEmail: input.Email,
                RecipientName: "Profissional Teste",
                FirstAccessToken: input.Token,
                ResendNonce: Guid.NewGuid().ToString("N")));

            var hrefMatch = Regex.Match(rendered.HtmlBody, @"href=""(?<url>[^""]+)""");
            if (!hrefMatch.Success)
            {
                return false.ToProperty().Label("href não encontrado no HTML renderizado");
            }

            var rawHref = WebUtility.HtmlDecode(hrefMatch.Groups["url"].Value);
            var uri = new Uri(rawHref);
            var expectedBase = input.FrontendUrl.TrimEnd('/');
            var pathMatches = string.Equals(
                $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}",
                $"{expectedBase}/recuperar-senha/redefinir",
                StringComparison.Ordinal);

            var query = HttpUtility.ParseQueryString(uri.Query);
            var decodedToken = query["token"];
            var decodedEmail = query["email"];

            var ok = pathMatches
                && string.Equals(decodedToken, input.Token, StringComparison.Ordinal)
                && string.Equals(decodedEmail, input.Email, StringComparison.Ordinal);

            return ok.ToProperty()
                .Label($"path={pathMatches}, tokenMatch={decodedToken == input.Token}, emailMatch={decodedEmail == input.Email}");
        }
    }
}
