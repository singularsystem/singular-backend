using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using SingularSystem.Controllers;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.FirstAccess
{
    public sealed class TokenInvalidationPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _counter;

        public void Dispose() => _harness.Dispose();

        // Feature: modulo-4-frontend-checkout-primeiro-acesso, Property 12: Reenvio e redefinição invalidam o token de uso único anterior
        // Validates: Requirements 2.1, 4.3, 9.10, 9.13
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(TokenInvalidationCaseArb) })]
        public Property Resend_and_successful_reset_invalidate_previous_token_while_weak_password_preserves_it(
            TokenInvalidationCase scenario)
        {
            var seq = Interlocked.Increment(ref _counter);
            var email = $"{scenario.EmailLocal}{seq}@{scenario.EmailDomain}";

            var user = new ApplicationUser
            {
                Id = Guid.NewGuid().ToString(),
                UserName = email,
                Email = email,
                FullName = "Usuario Token",
                IsActive = true,
                MustChangePassword = scenario.TestFirstAccessResend,
                EmailConfirmed = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            var createResult = _harness.UserManager.CreateAsync(user, "Init#1234").GetAwaiter().GetResult();
            if (!createResult.Succeeded)
            {
                return false.ToProperty().Label("Falha ao criar usuário.");
            }

            if (scenario.TestFirstAccessResend)
            {
                // 1. Emite token anterior T1
                var previousToken = _harness.UserManager.GeneratePasswordResetTokenAsync(user).GetAwaiter().GetResult();

                // 2. Reenvia primeiro acesso (chama UpdateSecurityStampAsync + gera T2)
                _harness.Scheduler.EnqueuedEmails.Clear();
                var (found, error) = _harness.ProvisioningService
                    .ResendFirstAccessAsync(user.Id, CancellationToken.None)
                    .GetAwaiter().GetResult();

                if (!found || error is not null || _harness.Scheduler.EnqueuedEmails.Count != 1)
                {
                    return false.ToProperty().Label($"ResendFirstAccessAsync falhou: found={found}, error={error}.");
                }

                var protectedNewToken = _harness.Scheduler.EnqueuedEmails[0].FirstAccessToken;
                if (string.IsNullOrWhiteSpace(protectedNewToken) ||
                    !protectedNewToken.StartsWith(CheckoutPayloadProtector.ProtectedTokenPrefix, StringComparison.Ordinal))
                {
                    return false.ToProperty().Label("Novo token não foi protegido corretamente no reenvio.");
                }
                var newToken = _harness.Protector.UnprotectToken(protectedNewToken);

                var firstAccessController = new UsersFirstAccessController(_harness.ProvisioningService, _harness.UserManager)
                {
                    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
                };

                // 3. T1 anterior DEVE falhar como token inválido
                var oldAttempt = firstAccessController.CompleteFirstAccess(new CompleteFirstAccessRequest
                {
                    Email = email,
                    Token = previousToken,
                    NewPassword = scenario.ValidPassword
                }).GetAwaiter().GetResult();

                if (!IsExpiredOrInvalidTokenResponse(oldAttempt))
                {
                    return false.ToProperty().Label("Token anterior T1 não foi invalidado após ResendFirstAccessAsync.");
                }

                // 4. Novo token T2 DEVE funcionar
                var newAttempt = firstAccessController.CompleteFirstAccess(new CompleteFirstAccessRequest
                {
                    Email = email,
                    Token = newToken,
                    NewPassword = scenario.ValidPassword
                }).GetAwaiter().GetResult();

                if (newAttempt is not OkObjectResult)
                {
                    return false.ToProperty().Label("Novo token T2 deveria ser aceito em CompleteFirstAccess.");
                }

                // 5. Reutilizar T2 DEVE falhar após conclusão
                var reuseAttempt = firstAccessController.CompleteFirstAccess(new CompleteFirstAccessRequest
                {
                    Email = email,
                    Token = newToken,
                    NewPassword = scenario.ValidPassword + "!"
                }).GetAwaiter().GetResult();

                return IsExpiredOrInvalidTokenResponse(reuseAttempt).ToProperty()
                    .Label("Token T2 deveria estar invalidado após o uso bem-sucedido.");
            }
            else
            {
                // Cenário de redefinição de senha via reset-password-with-token
                var token = _harness.UserManager.GeneratePasswordResetTokenAsync(user).GetAwaiter().GetResult();

                using var cache = new MemoryCache(new MemoryCacheOptions());
                var resetController = new PasswordResetController(
                    new EmailRateLimiter(cache),
                    new RecordingBackgroundJobClient(),
                    new CapturingLogger<PasswordResetController>())
                {
                    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
                };

                // 1. Senha inválida falha com HTTP 400 (expiredOrInvalidToken=false) e preserva o token
                var weakAttempt = resetController.ResetPasswordWithToken(
                    new ResetPasswordWithTokenRequest
                    {
                        Email = email,
                        Token = token,
                        NewPassword = scenario.InvalidPassword
                    },
                    _harness.UserManager).GetAwaiter().GetResult();

                if (weakAttempt is not BadRequestObjectResult || IsExpiredOrInvalidTokenResponse(weakAttempt))
                {
                    return false.ToProperty()
                        .Label("Falha por senha inválida não deveria marcar expiredOrInvalidToken=true.");
                }

                // 2. Imediatamente depois, o MESMO token com senha válida ainda é aceito (Req 9.13)
                var validAttempt = resetController.ResetPasswordWithToken(
                    new ResetPasswordWithTokenRequest
                    {
                        Email = email,
                        Token = token,
                        NewPassword = scenario.ValidPassword
                    },
                    _harness.UserManager).GetAwaiter().GetResult();

                if (validAttempt is not OkObjectResult)
                {
                    return false.ToProperty()
                        .Label("Mesmo token deveria continuar utilizável após falha por senha inválida.");
                }

                // 3. Após sucesso, reutilizar o mesmo token falha (Req 9.10)
                var replayAttempt = resetController.ResetPasswordWithToken(
                    new ResetPasswordWithTokenRequest
                    {
                        Email = email,
                        Token = token,
                        NewPassword = scenario.ValidPassword + "9"
                    },
                    _harness.UserManager).GetAwaiter().GetResult();

                return IsExpiredOrInvalidTokenResponse(replayAttempt).ToProperty()
                    .Label("Token de redefinição deveria estar invalidado após ResetPasswordWithToken bem-sucedido.");
            }
        }

        private static bool IsExpiredOrInvalidTokenResponse(IActionResult result)
        {
            if (result is not BadRequestObjectResult bad || bad.Value is not ApiResponse<object> resp || resp.Data is null)
            {
                return false;
            }

            var json = JsonSerializer.Serialize(resp.Data);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("expiredOrInvalidToken", out var prop) && prop.GetBoolean();
        }

        public sealed record TokenInvalidationCase(
            bool TestFirstAccessResend,
            string EmailLocal,
            string EmailDomain,
            string ValidPassword,
            string InvalidPassword);

        public static class TokenInvalidationCaseArb
        {
            private static readonly char[] LowerChars = "abcdefghijklmnopqrstuvwxyz".ToCharArray();
            private static readonly char[] SpecialChars = "!@#$%&*".ToCharArray();

            public static Arbitrary<TokenInvalidationCase> Arbitrary()
            {
                var localGen = from len in Gen.Choose(4, 10)
                               from chars in Gen.ArrayOf(len, Gen.Elements(LowerChars))
                               select new string(chars);

                var domainGen = Gen.Elements("singular.test", "clinica.com.br", "escola.edu.br");

                var validPwdGen = from len in Gen.Choose(4, 10)
                                  from chars in Gen.ArrayOf(len, Gen.Elements(LowerChars))
                                  from digit in Gen.Choose(10, 99)
                                  from special in Gen.Elements(SpecialChars)
                                  select $"{new string(chars)}{digit}{special}";

                // Sempre viola ao menos uma regra do Identity (curta, sem dígito ou sem não-alfanumérico)
                var invalidPwdGen = Gen.Elements(
                    "a1!",          // < 6 caracteres
                    "abcdef12",     // sem caractere não alfanumérico
                    "abcdef!@",     // sem dígito
                    "123456!@",     // sem letra minúscula
                    "somenteletras");

                var gen = from testResend in Arb.Default.Bool().Generator
                          from local in localGen
                          from domain in domainGen
                          from validPwd in validPwdGen
                          from invalidPwd in invalidPwdGen
                          select new TokenInvalidationCase(testResend, local, domain, validPwd, invalidPwd);

                return gen.ToArbitrary();
            }
        }
    }
}
