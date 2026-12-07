using System;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using SingularSystem.Controllers;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using SingularSystem.Tests.FirstAccess;

namespace SingularSystem.Tests.Validation
{
    public sealed class EmailValidationPropertyTests
    {
        // Feature: modulo-4-frontend-checkout-primeiro-acesso, Property 10: Validação de formato e tamanho de e-mail é consistente
        // Validates: Requirements 4.1, 4.5, 9.1, 9.2
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(EmailInputArb) })]
        public Property Email_validation_is_consistent_and_invalid_inputs_return_400_without_consuming_rate_limit(string rawEmail)
        {
            var expectedValid = ReferenceIsValidEmail(rawEmail);
            var actualValid = PublicAccountEmailValidator.TryValidateAndNormalize(rawEmail, out var normalized);

            if (actualValid != expectedValid)
            {
                return false.ToProperty()
                    .Label($"Divergência no validador para '{rawEmail}': expected={expectedValid}, actual={actualValid}.");
            }

            if (actualValid && normalized != rawEmail.Trim().ToLowerInvariant())
            {
                return false.ToProperty().Label("E-mail normalizado diverge de trim+lowercase.");
            }

            // Verifica ambos os controllers públicos (first-access/resend e forgot-password)
            using var cacheResend = new MemoryCache(new MemoryCacheOptions());
            var counterResend = new CountingEmailRateLimiter(new EmailRateLimiter(cacheResend));
            var jobsResend = new RecordingBackgroundJobClient();
            var resendController = new UsersFirstAccessController(
                counterResend,
                jobsResend,
                new CapturingLogger<UsersFirstAccessController>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var resendResult = resendController.FirstAccessResendPublic(
                new FirstAccessResendPublicRequest { Email = rawEmail });

            using var cacheForgot = new MemoryCache(new MemoryCacheOptions());
            var counterForgot = new CountingEmailRateLimiter(new EmailRateLimiter(cacheForgot));
            var jobsForgot = new RecordingBackgroundJobClient();
            var forgotController = new PasswordResetController(
                counterForgot,
                jobsForgot,
                new CapturingLogger<PasswordResetController>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var forgotResult = forgotController.ForgotPassword(
                new ForgotPasswordRequest { Email = rawEmail });

            if (!expectedValid)
            {
                var resendIs400 = resendResult is BadRequestObjectResult;
                var forgotIs400 = forgotResult is BadRequestObjectResult;
                var noRateLimitHit = counterResend.AcquireCalls == 0 && counterForgot.AcquireCalls == 0;
                var noJobsEnqueued = jobsResend.CreatedJobs.Count == 0 && jobsForgot.CreatedJobs.Count == 0;

                return (resendIs400 && forgotIs400 && noRateLimitHit && noJobsEnqueued).ToProperty()
                    .Label($"Entrada inválida '{rawEmail}' deve retornar 400 sem contar no rate limit (resend400={resendIs400}, forgot400={forgotIs400}, rlCalls={counterResend.AcquireCalls}/{counterForgot.AcquireCalls}).");
            }

            var resendIs200 = resendResult is OkObjectResult;
            var forgotIs200 = forgotResult is OkObjectResult;
            var rateLimitHitOnce = counterResend.AcquireCalls == 1 && counterForgot.AcquireCalls == 1;
            var jobsEnqueuedOnce = jobsResend.CreatedJobs.Count == 1 && jobsForgot.CreatedJobs.Count == 1;

            return (resendIs200 && forgotIs200 && rateLimitHitOnce && jobsEnqueuedOnce).ToProperty()
                .Label($"Entrada válida '{rawEmail}' deve retornar 200 e enfileirar 1 job em ambos os endpoints.");
        }

        private static bool ReferenceIsValidEmail(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 254)
            {
                return false;
            }

            if (trimmed.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)))
            {
                return false;
            }

            return ProvisioningService.IsValidEmailFormat(trimmed);
        }

        public static class EmailInputArb
        {
            private static readonly char[] Alpha = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789".ToCharArray();

            public static Arbitrary<string> Arbitrary()
            {
                var validGen = from localLen in Gen.Choose(2, 16)
                               from localChars in Gen.ArrayOf(localLen, Gen.Elements(Alpha))
                               from domLen in Gen.Choose(2, 12)
                               from domChars in Gen.ArrayOf(domLen, Gen.Elements(Alpha))
                               from tld in Gen.Elements("com", "com.br", "org", "edu.br")
                               from padLeft in Gen.Elements("", " ", "  ")
                               from padRight in Gen.Elements("", " ", "\t")
                               select $"{padLeft}{new string(localChars)}@{new string(domChars)}.{tld}{padRight}";

                var tooLongGen = from extra in Gen.Choose(1, 30)
                                 let local = new string('a', 245 + extra)
                                 select $"{local}@ex.com";

                var missingAtGen = from len in Gen.Choose(1, 20)
                                   from chars in Gen.ArrayOf(len, Gen.Elements(Alpha))
                                   select new string(chars);

                var missingTldGen = from len in Gen.Choose(2, 10)
                                    from chars in Gen.ArrayOf(len, Gen.Elements(Alpha))
                                    select $"{new string(chars)}@localhost";

                var withControlGen = from len in Gen.Choose(2, 8)
                                     from chars in Gen.ArrayOf(len, Gen.Elements(Alpha))
                                     from ctrl in Gen.Elements("\r", "\n", "\0", " ")
                                     select $"{new string(chars)}{ctrl}x@singular.com";

                var emptyOrSpacesGen = Gen.Elements("", " ", "   ", "\t\n");

                var arbitraryStringGen = Gen.OneOf(
                    validGen,
                    tooLongGen,
                    missingAtGen,
                    missingTldGen,
                    withControlGen,
                    emptyOrSpacesGen);

                return arbitraryStringGen.ToArbitrary();
            }
        }
    }
}
