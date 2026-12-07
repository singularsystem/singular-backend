using System;
using System.Collections.Generic;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using SingularSystem.Controllers;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using SingularSystem.Tests.FirstAccess;

namespace SingularSystem.Tests.LogSanitization
{
    public sealed class FirstAccessLogSanitizationPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _counter;

        public void Dispose() => _harness.Dispose();

        // Feature: modulo-4-frontend-checkout-primeiro-acesso, Property 7: Sanitização de log omite token, e-mail e senha em texto claro
        // Validates: Requirements 2.5, 4.10, 9.15, 17.5
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(EndpointSecretCaseArb) })]
        public Property All_four_public_endpoints_and_sanitizer_never_leak_token_email_or_password(EndpointSecretCase testCase)
        {
            var seq = System.Threading.Interlocked.Increment(ref _counter);
            var uniqueEmail = $"{testCase.EmailLocal}{seq}@{testCase.EmailDomain}";
            var rawToken = testCase.Token;
            var rawPassword = testCase.Password;

            // 1. Verifica sanitização direta via LogSanitizer em formatos de log realistas (JSON, chave=valor, query e exceção)
            var rawJsonLine =
                $"POST /api/v1/users/{testCase.RouteSegment} payload={{\"email\": \"{uniqueEmail}\", \"token\": \"{rawToken}\", \"newPassword\": \"{rawPassword}\"}}";
            var rawKvLine =
                $"Endpoint={testCase.RouteSegment} email={uniqueEmail} token={rawToken} newPassword={rawPassword}";
            var rawEx = new InvalidOperationException(
                $"Falha em {testCase.RouteSegment} para {uniqueEmail} com token={rawToken} e senha={rawPassword}");

            var sanitizedLines = new List<string>
            {
                LogSanitizer.Sanitize(rawJsonLine),
                LogSanitizer.Sanitize(rawKvLine),
                LogSanitizer.SanitizeException(rawEx)
            };

            // 2. Executa o endpoint real correspondente e captura TODAS as mensagens gravadas em ILogger
            var capturedLogs = ExecuteEndpointAndCaptureLogs(testCase.Endpoint, uniqueEmail, rawToken, rawPassword);
            sanitizedLines.AddRange(capturedLogs);

            foreach (var line in sanitizedLines)
            {
                if (line.Contains(rawToken, StringComparison.Ordinal))
                {
                    return false.ToProperty().Label($"Token vazou no log ({testCase.RouteSegment}): {line}");
                }

                if (line.Contains(rawPassword, StringComparison.Ordinal))
                {
                    return false.ToProperty().Label($"Senha vazou no log ({testCase.RouteSegment}): {line}");
                }

                if (line.Contains(uniqueEmail, StringComparison.OrdinalIgnoreCase))
                {
                    return false.ToProperty().Label($"E-mail em texto claro vazou no log ({testCase.RouteSegment}): {line}");
                }
            }

            return (capturedLogs.Count > 0).ToProperty()
                .Label($"Endpoint {testCase.RouteSegment} deve emitir ao menos um log sanitizado.");
        }

        private List<string> ExecuteEndpointAndCaptureLogs(
            PublicEndpointKind endpoint,
            string email,
            string token,
            string password)
        {
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var rateLimiter = new EmailRateLimiter(cache);
            var bgJobs = new RecordingBackgroundJobClient();

            switch (endpoint)
            {
                case PublicEndpointKind.FirstAccessResend:
                {
                    var logger = new SingularSystem.Tests.Checkout.CapturingLogger<UsersFirstAccessController>();
                    var controller = new UsersFirstAccessController(rateLimiter, bgJobs, logger)
                    {
                        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
                    };
                    controller.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = email });
                    return logger.Messages;
                }

                case PublicEndpointKind.ForgotPassword:
                {
                    var logger = new SingularSystem.Tests.Checkout.CapturingLogger<PasswordResetController>();
                    var controller = new PasswordResetController(rateLimiter, bgJobs, logger)
                    {
                        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
                    };
                    controller.ForgotPassword(new ForgotPasswordRequest { Email = email });
                    return logger.Messages;
                }

                case PublicEndpointKind.CompleteFirstAccess:
                {
                    var logger = new SingularSystem.Tests.Checkout.CapturingLogger<UsersFirstAccessController>();
                    var controller = new UsersFirstAccessController(
                        _harness.ProvisioningService,
                        _harness.UserManager,
                        rateLimiter,
                        bgJobs,
                        logger)
                    {
                        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
                    };
                    // Cobre tanto caminho de erro (usuário/token inválido) quanto caminho com usuário ativo existente
                    var user = CreateActiveUser(email, mustChangePassword: true);
                    controller.CompleteFirstAccess(new CompleteFirstAccessRequest
                    {
                        Email = email,
                        Token = token,
                        NewPassword = password
                    }).GetAwaiter().GetResult();

                    // Também exercita caminho de sucesso com token real do Identity
                    var validToken = _harness.UserManager.GeneratePasswordResetTokenAsync(user).GetAwaiter().GetResult();
                    controller.CompleteFirstAccess(new CompleteFirstAccessRequest
                    {
                        Email = email,
                        Token = validToken,
                        NewPassword = password
                    }).GetAwaiter().GetResult();

                    return logger.Messages;
                }

                case PublicEndpointKind.ResetPasswordWithToken:
                default:
                {
                    var logger = new SingularSystem.Tests.Checkout.CapturingLogger<PasswordResetController>();
                    var controller = new PasswordResetController(rateLimiter, bgJobs, logger)
                    {
                        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
                    };
                    var user = CreateActiveUser(email, mustChangePassword: false);
                    controller.ResetPasswordWithToken(
                        new ResetPasswordWithTokenRequest
                        {
                            Email = email,
                            Token = token,
                            NewPassword = password
                        },
                        _harness.UserManager).GetAwaiter().GetResult();

                    var validToken = _harness.UserManager.GeneratePasswordResetTokenAsync(user).GetAwaiter().GetResult();
                    controller.ResetPasswordWithToken(
                        new ResetPasswordWithTokenRequest
                        {
                            Email = email,
                            Token = validToken,
                            NewPassword = password
                        },
                        _harness.UserManager).GetAwaiter().GetResult();

                    return logger.Messages;
                }
            }
        }

        private ApplicationUser CreateActiveUser(string email, bool mustChangePassword)
        {
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid().ToString(),
                UserName = email,
                Email = email,
                FullName = "Usuario Teste",
                IsActive = true,
                MustChangePassword = mustChangePassword,
                EmailConfirmed = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            var result = _harness.UserManager.CreateAsync(user, "Init#1234").GetAwaiter().GetResult();
            if (!result.Succeeded)
            {
                throw new InvalidOperationException(string.Join("; ", result.Errors.Select(e => e.Description)));
            }
            return user;
        }

        public enum PublicEndpointKind
        {
            CompleteFirstAccess,
            FirstAccessResend,
            ForgotPassword,
            ResetPasswordWithToken
        }

        public sealed class EndpointSecretCase
        {
            public PublicEndpointKind Endpoint { get; }
            public string EmailLocal { get; }
            public string EmailDomain { get; }
            public string Token { get; }
            public string Password { get; }

            public string RouteSegment => Endpoint switch
            {
                PublicEndpointKind.CompleteFirstAccess => "complete-first-access",
                PublicEndpointKind.FirstAccessResend => "first-access/resend",
                PublicEndpointKind.ForgotPassword => "forgot-password",
                PublicEndpointKind.ResetPasswordWithToken => "reset-password-with-token",
                _ => "unknown"
            };

            public EndpointSecretCase(
                PublicEndpointKind endpoint,
                string emailLocal,
                string emailDomain,
                string token,
                string password)
            {
                Endpoint = endpoint;
                EmailLocal = emailLocal;
                EmailDomain = emailDomain;
                Token = token;
                Password = password;
            }
        }

        public static class EndpointSecretCaseArb
        {
            private static readonly char[] LowerChars = "abcdefghijklmnopqrstuvwxyz".ToCharArray();
            private static readonly char[] Base64Chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/".ToCharArray();
            private static readonly char[] SpecialChars = "!@#$%&*-_?".ToCharArray();

            public static Arbitrary<EndpointSecretCase> Arbitrary()
            {
                var endpointGen = Gen.Elements(
                    PublicEndpointKind.CompleteFirstAccess,
                    PublicEndpointKind.FirstAccessResend,
                    PublicEndpointKind.ForgotPassword,
                    PublicEndpointKind.ResetPasswordWithToken);

                var localGen = from len in Gen.Choose(4, 12)
                               from chars in Gen.ArrayOf(len, Gen.Elements(LowerChars))
                               select new string(chars);

                var domainGen = Gen.Elements("singular.test", "clinica.org.br", "escola.edu.br", "exemplo.com");

                var tokenGen = from len in Gen.Choose(42, 72)
                               from chars in Gen.ArrayOf(len, Gen.Elements(Base64Chars))
                               from pad in Gen.Elements("", "=", "==")
                               select "CfDJ8" + new string(chars) + pad;

                var passwordGen = from len in Gen.Choose(6, 14)
                                  from lowers in Gen.ArrayOf(len, Gen.Elements(LowerChars))
                                  from digit in Gen.Choose(10, 99)
                                  from special in Gen.Elements(SpecialChars)
                                  select $"{new string(lowers)}{digit}{special}";

                var caseGen = from ep in endpointGen
                              from local in localGen
                              from domain in domainGen
                              from token in tokenGen
                              from pwd in passwordGen
                              select new EndpointSecretCase(ep, local, domain, token, pwd);

                return caseGen.ToArbitrary();
            }
        }
    }
}
