using System;
using System.Globalization;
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

namespace SingularSystem.Tests.RateLimit
{
    public sealed class EmailRateLimiterPropertyTests
    {
        // Feature: modulo-4-frontend-checkout-primeiro-acesso, Property 11: Limite por e-mail normalizado bloqueia a partir da quarta requisição na janela
        // Validates: Requirements 4.6, 4.7, 9.7, 9.8
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(RateLimitSequenceCaseArb) })]
        public Property Normalized_email_rate_limit_blocks_from_fourth_request_with_valid_retry_after(
            RateLimitSequenceCase scenario)
        {
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var clock = new FakeTimeProvider();
            var rateLimiter = new EmailRateLimiter(cache, clock);
            var bgJobs = new RecordingBackgroundJobClient();

            for (var i = 0; i < scenario.EmailVariants.Length; i++)
            {
                var variant = scenario.EmailVariants[i];
                var httpContext = new DefaultHttpContext();
                IActionResult result;

                if (scenario.UseForgotPassword)
                {
                    var controller = new PasswordResetController(
                        rateLimiter,
                        bgJobs,
                        new CapturingLogger<PasswordResetController>())
                    {
                        ControllerContext = new ControllerContext { HttpContext = httpContext }
                    };
                    result = controller.ForgotPassword(new ForgotPasswordRequest { Email = variant });
                }
                else
                {
                    var controller = new UsersFirstAccessController(
                        rateLimiter,
                        bgJobs,
                        new CapturingLogger<UsersFirstAccessController>())
                    {
                        ControllerContext = new ControllerContext { HttpContext = httpContext }
                    };
                    result = controller.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = variant });
                }

                if (i < 3)
                {
                    if (result is not OkObjectResult)
                    {
                        return false.ToProperty()
                            .Label($"Requisição #{i + 1} ('{variant}') deveria retornar HTTP 200.");
                    }

                    if (bgJobs.CreatedJobs.Count != i + 1)
                    {
                        return false.ToProperty()
                            .Label($"Requisição #{i + 1} deveria enfileirar exatamente 1 job (total={bgJobs.CreatedJobs.Count}).");
                    }
                }
                else
                {
                    if (result is not ObjectResult obj || obj.StatusCode != StatusCodes.Status429TooManyRequests)
                    {
                        return false.ToProperty()
                            .Label($"Requisição #{i + 1} ('{variant}') deveria retornar HTTP 429.");
                    }

                    var retryHeader = httpContext.Response.Headers.RetryAfter.ToString();
                    if (!int.TryParse(retryHeader, NumberStyles.Integer, CultureInfo.InvariantCulture, out var retrySeconds) ||
                        retrySeconds < 1 || retrySeconds > 3600)
                    {
                        return false.ToProperty()
                            .Label($"Retry-After inválido na requisição #{i + 1}: '{retryHeader}'.");
                    }

                    if (bgJobs.CreatedJobs.Count != 3)
                    {
                        return false.ToProperty()
                            .Label($"Requisição bloqueada #{i + 1} não deveria enfileirar job (total={bgJobs.CreatedJobs.Count}).");
                    }
                }

                // Avança alguns segundos dentro da mesma janela de 60 minutos
                clock.Advance(TimeSpan.FromSeconds(15));
            }

            return true.ToProperty();
        }

        public sealed record RateLimitSequenceCase(bool UseForgotPassword, string[] EmailVariants);

        public static class RateLimitSequenceCaseArb
        {
            private static readonly char[] LowerChars = "abcdefghijklmnopqrstuvwxyz".ToCharArray();

            public static Arbitrary<RateLimitSequenceCase> Arbitrary()
            {
                var localGen = from len in Gen.Choose(4, 10)
                               from chars in Gen.ArrayOf(len, Gen.Elements(LowerChars))
                               select new string(chars);

                var domainGen = Gen.Elements("singular.com.br", "clinica.org", "escola.edu.br");

                var gen = from useForgot in Arb.Default.Bool().Generator
                          from local in localGen
                          from domain in domainGen
                          from extraRequests in Gen.Choose(1, 3)
                          from masks in Gen.ArrayOf(3 + extraRequests, Gen.Choose(0, 7))
                          let baseEmail = $"{local}@{domain}"
                          let variants = masks.Select(m => ApplyVariant(baseEmail, m)).ToArray()
                          select new RateLimitSequenceCase(useForgot, variants);

                return gen.ToArbitrary();
            }

            private static string ApplyVariant(string email, int mask)
            {
                var transformed = (mask & 1) != 0 ? email.ToUpperInvariant() : email;
                if ((mask & 2) != 0)
                {
                    transformed = "  " + transformed;
                }
                if ((mask & 4) != 0)
                {
                    transformed += " \t";
                }
                if (mask == 3 && transformed.Length > 2)
                {
                    // Mix case
                    var chars = transformed.ToCharArray();
                    for (var i = 0; i < chars.Length; i += 2)
                    {
                        chars[i] = char.ToUpperInvariant(chars[i]);
                    }
                    transformed = new string(chars);
                }
                return transformed;
            }
        }
    }
}
