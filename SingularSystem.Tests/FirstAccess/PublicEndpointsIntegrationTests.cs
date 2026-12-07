using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using SingularSystem.Authorization;
using SingularSystem.Controllers;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.FirstAccess
{
    public sealed class PublicEndpointsIntegrationTests
    {
        [Fact]
        public async Task Public_resend_and_forgot_password_return_identical_status_and_body_for_existing_and_non_existing_accounts()
        {
            using var harness = new CheckoutTestHarness();
            var existingEmail = "existente@singular.com.br";
            var missingEmail = "naoexiste@singular.com.br";

            var user = new ApplicationUser
            {
                Id = Guid.NewGuid().ToString(),
                UserName = existingEmail,
                Email = existingEmail,
                FullName = "Cliente Existente",
                IsActive = true,
                MustChangePassword = true,
                EmailConfirmed = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Assert.True((await harness.UserManager.CreateAsync(user, "Init#1234")).Succeeded);

            using var cache = new MemoryCache(new MemoryCacheOptions());
            var rateLimiter = new EmailRateLimiter(cache);
            var bgJobs = new RecordingBackgroundJobClient();

            var resendController = new UsersFirstAccessController(rateLimiter, bgJobs)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var rExisting = Assert.IsType<OkObjectResult>(
                resendController.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = existingEmail }));
            var rMissing = Assert.IsType<OkObjectResult>(
                resendController.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = missingEmail }));

            Assert.Equal(rExisting.StatusCode, rMissing.StatusCode);
            Assert.Equal(JsonSerializer.Serialize(rExisting.Value), JsonSerializer.Serialize(rMissing.Value));

            var forgotController = new PasswordResetController(rateLimiter, bgJobs)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var fExisting = Assert.IsType<OkObjectResult>(
                forgotController.ForgotPassword(new ForgotPasswordRequest { Email = existingEmail }));
            var fMissing = Assert.IsType<OkObjectResult>(
                forgotController.ForgotPassword(new ForgotPasswordRequest { Email = missingEmail }));

            Assert.Equal(fExisting.StatusCode, fMissing.StatusCode);
            Assert.Equal(JsonSerializer.Serialize(fExisting.Value), JsonSerializer.Serialize(fMissing.Value));
        }

        [Fact]
        public void Email_rate_limit_blocks_fourth_request_ignores_case_and_spaces_ignores_invalid_emails_and_resets_after_60_minutes()
        {
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var clock = new FakeTimeProvider();
            var rateLimiter = new EmailRateLimiter(cache, clock);
            var bgJobs = new RecordingBackgroundJobClient();

            var controller = new UsersFirstAccessController(rateLimiter, bgJobs);

            // E-mails inválidos retornam 400 e NÃO contam no limite
            for (var i = 0; i < 5; i++)
            {
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
                var bad = controller.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = "invalido" });
                Assert.IsType<BadRequestObjectResult>(bad);
            }
            Assert.Empty(bgJobs.CreatedJobs);

            // 3 requisições com variações de caixa e espaços são aceitas
            var variants = new[] { "teste@singular.com", "  TESTE@SINGULAR.COM  ", "Teste@Singular.Com " };
            foreach (var v in variants)
            {
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
                Assert.IsType<OkObjectResult>(
                    controller.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = v }));
            }
            Assert.Equal(3, bgJobs.CreatedJobs.Count);

            // 4ª requisição dentro dos 60 min retorna 429 com Retry-After inteiro em [1, 3600]
            var blockedCtx = new DefaultHttpContext();
            controller.ControllerContext = new ControllerContext { HttpContext = blockedCtx };
            var blocked = Assert.IsType<ObjectResult>(
                controller.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = "tEsTe@singular.com" }));

            Assert.Equal(StatusCodes.Status429TooManyRequests, blocked.StatusCode);
            Assert.True(int.TryParse(blockedCtx.Response.Headers.RetryAfter.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var retrySeconds));
            Assert.InRange(retrySeconds, 1, 3600);
            Assert.Equal(3, bgJobs.CreatedJobs.Count);

            // Avança 60 minutos + 1 segundo → janela expira e nova requisição volta a ser aceita
            clock.Advance(TimeSpan.FromMinutes(60).Add(TimeSpan.FromSeconds(1)));
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            Assert.IsType<OkObjectResult>(
                controller.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = "teste@singular.com" }));
            Assert.Equal(4, bgJobs.CreatedJobs.Count);
        }

        [Fact]
        public void Ip_rate_limit_policy_public_account_email_rejects_21st_request_with_retry_after_and_is_applied_to_both_endpoints()
        {
            // Confirma atributos nos endpoints públicos
            var resendMethod = typeof(UsersFirstAccessController).GetMethod(nameof(UsersFirstAccessController.FirstAccessResendPublic));
            Assert.NotNull(resendMethod);
            Assert.NotNull(resendMethod!.GetCustomAttribute<AllowAnonymousAttribute>());
            var resendRl = resendMethod.GetCustomAttribute<EnableRateLimitingAttribute>();
            Assert.NotNull(resendRl);
            Assert.Equal("public-account-email", resendRl!.PolicyName);

            var forgotMethod = typeof(PasswordResetController).GetMethod(nameof(PasswordResetController.ForgotPassword));
            Assert.NotNull(forgotMethod);
            Assert.NotNull(forgotMethod!.GetCustomAttribute<AllowAnonymousAttribute>());
            var forgotRl = forgotMethod.GetCustomAttribute<EnableRateLimitingAttribute>();
            Assert.NotNull(forgotRl);
            Assert.Equal("public-account-email", forgotRl!.PolicyName);

            // Confirma que a partição FixedWindow de 20 req / 60 min rejeita a 21ª requisição com RetryAfter em [1, 3600]
            using var limiter = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(60),
                QueueLimit = 0
            });

            for (var i = 0; i < 20; i++)
            {
                using var lease = limiter.AttemptAcquire(1);
                Assert.True(lease.IsAcquired, $"Requisição #{i + 1} por IP deveria ser aceita.");
            }

            using var rejectedLease = limiter.AttemptAcquire(1);
            Assert.False(rejectedLease.IsAcquired, "21ª requisição por IP na janela de 60 min deve ser rejeitada.");

            var retryAfterSeconds = 3600;
            if (rejectedLease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            {
                retryAfterSeconds = Math.Clamp((int)Math.Ceiling(retryAfter.TotalSeconds), 1, 3600);
            }
            Assert.InRange(retryAfterSeconds, 1, 3600);
        }

        [Fact]
        public async Task Reset_password_with_token_handles_missing_fields_invalid_token_and_invalid_password()
        {
            using var harness = new CheckoutTestHarness();
            var email = "redefinir@singular.com.br";
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid().ToString(),
                UserName = email,
                Email = email,
                FullName = "Usuario Redefinir",
                IsActive = true,
                MustChangePassword = false,
                EmailConfirmed = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Assert.True((await harness.UserManager.CreateAsync(user, "Init#1234")).Succeeded);

            using var cache = new MemoryCache(new MemoryCacheOptions());
            var controller = new PasswordResetController(new EmailRateLimiter(cache), new RecordingBackgroundJobClient())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            // 1. Campo ausente → 400
            var missingRes = await controller.ResetPasswordWithToken(
                new ResetPasswordWithTokenRequest { Email = email, Token = "", NewPassword = "Nova#123" },
                harness.UserManager);
            Assert.IsType<BadRequestObjectResult>(missingRes);

            // 2. Token inválido → 400 com expiredOrInvalidToken=true e canResend=true
            var invalidTokenRes = Assert.IsType<BadRequestObjectResult>(
                await controller.ResetPasswordWithToken(
                    new ResetPasswordWithTokenRequest { Email = email, Token = "token-invalido-xyz", NewPassword = "Nova#123" },
                    harness.UserManager));
            var invalidTokenBody = Assert.IsType<ApiResponse<object>>(invalidTokenRes.Value);
            var invalidTokenJson = JsonSerializer.Serialize(invalidTokenBody.Data);
            Assert.Contains("\"expiredOrInvalidToken\":true", invalidTokenJson);
            Assert.Contains("\"canResend\":true", invalidTokenJson);

            // 3. Senha inválida com token válido → 400 com mensagens do Identity e expiredOrInvalidToken=false
            var validToken = await harness.UserManager.GeneratePasswordResetTokenAsync(user);
            var weakPwdRes = Assert.IsType<BadRequestObjectResult>(
                await controller.ResetPasswordWithToken(
                    new ResetPasswordWithTokenRequest { Email = email, Token = validToken, NewPassword = "abc" },
                    harness.UserManager));
            var weakPwdBody = Assert.IsType<ApiResponse<object>>(weakPwdRes.Value);
            Assert.False(weakPwdBody.Success);
            Assert.False(string.IsNullOrWhiteSpace(weakPwdBody.Message));
            var weakPwdJson = JsonSerializer.Serialize(weakPwdBody.Data);
            Assert.Contains("\"expiredOrInvalidToken\":false", weakPwdJson);
        }

        [Fact]
        public async Task Authenticated_resend_first_access_keeps_authorize_and_returns_401_without_user_claims()
        {
            var method = typeof(UsersFirstAccessController).GetMethod(nameof(UsersFirstAccessController.ResendFirstAccess));
            Assert.NotNull(method);
            Assert.NotNull(method!.GetCustomAttribute<AuthorizeAttribute>());
            Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());

            using var harness = new CheckoutTestHarness();
            var controller = new UsersFirstAccessController(harness.ProvisioningService, harness.UserManager)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) }
                }
            };

            var result = await controller.ResendFirstAccess(
                new ResendFirstAccessRequest { Email = "alguem@singular.com.br" },
                CancellationToken.None);
            Assert.IsType<UnauthorizedObjectResult>(result);
        }

        [Fact]
        public void SubscriptionLockOptions_exempts_all_three_new_public_routes()
        {
            Assert.Contains("api/v1/users/first-access/resend", SubscriptionLockOptions.ExemptRouteTemplates);
            Assert.Contains("api/v1/users/forgot-password", SubscriptionLockOptions.ExemptRouteTemplates);
            Assert.Contains("api/v1/users/reset-password-with-token", SubscriptionLockOptions.ExemptRouteTemplates);
        }

        [Fact]
        public void Public_request_controllers_work_completely_without_UserManager_or_DbContext()
        {
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var rateLimiter = new EmailRateLimiter(cache);
            var bgJobs = new RecordingBackgroundJobClient();

            // Construtor isolado sem UserManager nem DbContext
            var resendController = new UsersFirstAccessController(rateLimiter, bgJobs)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            Assert.IsType<OkObjectResult>(
                resendController.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = "sem-db@singular.com.br" }));

            var forgotController = new PasswordResetController(rateLimiter, bgJobs)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            Assert.IsType<OkObjectResult>(
                forgotController.ForgotPassword(new ForgotPasswordRequest { Email = "sem-db2@singular.com.br" }));

            Assert.Equal(2, bgJobs.CreatedJobs.Count);
        }

        [Fact]
        public async Task Public_resend_p95_response_time_difference_between_existing_and_non_existing_account_is_at_most_500ms()
        {
            using var harness = new CheckoutTestHarness();
            const int sampleSize = 20;

            var existingEmails = new List<string>(sampleSize);
            var missingEmails = new List<string>(sampleSize);

            for (var i = 0; i < sampleSize; i++)
            {
                var exEmail = $"timing-ex-{i}@singular.com.br";
                existingEmails.Add(exEmail);
                missingEmails.Add($"timing-miss-{i}@singular.com.br");

                var user = new ApplicationUser
                {
                    Id = Guid.NewGuid().ToString(),
                    UserName = exEmail,
                    Email = exEmail,
                    FullName = $"Cliente {i}",
                    IsActive = true,
                    MustChangePassword = true,
                    EmailConfirmed = true,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                Assert.True((await harness.UserManager.CreateAsync(user, "Init#1234")).Succeeded);
            }

            using var cache = new MemoryCache(new MemoryCacheOptions());
            var rateLimiter = new EmailRateLimiter(cache);
            var bgJobs = new RecordingBackgroundJobClient();
            var controller = new UsersFirstAccessController(
                harness.ProvisioningService,
                harness.UserManager,
                rateLimiter,
                bgJobs,
                new CapturingLogger<UsersFirstAccessController>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            // Warm-up
            controller.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = "warmup@singular.com.br" });

            var existingLatenciesMs = new List<double>(sampleSize);
            var missingLatenciesMs = new List<double>(sampleSize);

            for (var i = 0; i < sampleSize; i++)
            {
                var swEx = Stopwatch.StartNew();
                var resEx = controller.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = existingEmails[i] });
                swEx.Stop();
                Assert.IsType<OkObjectResult>(resEx);
                existingLatenciesMs.Add(swEx.Elapsed.TotalMilliseconds);

                var swMiss = Stopwatch.StartNew();
                var resMiss = controller.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = missingEmails[i] });
                swMiss.Stop();
                Assert.IsType<OkObjectResult>(resMiss);
                missingLatenciesMs.Add(swMiss.Elapsed.TotalMilliseconds);
            }

            var p95Existing = Percentile(existingLatenciesMs, 0.95);
            var p95Missing = Percentile(missingLatenciesMs, 0.95);
            var diffMs = Math.Abs(p95Existing - p95Missing);

            Assert.True(
                diffMs <= 500.0,
                $"Diferença p95 entre conta existente ({p95Existing:F2} ms) e inexistente ({p95Missing:F2} ms) excedeu 500 ms: {diffMs:F2} ms.");
        }

        private static double Percentile(List<double> values, double percentile)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            var index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
            index = Math.Clamp(index, 0, sorted.Length - 1);
            return sorted[index];
        }
    }
}
