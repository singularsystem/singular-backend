using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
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
    /// <summary>
    /// Revisão de segurança automatizada dos 4 endpoints públicos (Task 18.1 — Req 11.22, 2.5, 4.2, 4.10, 9.3, 9.15):
    /// - first-access/resend
    /// - forgot-password
    /// - reset-password-with-token
    /// - complete-first-access
    /// </summary>
    public sealed class PublicEndpointsSecurityReviewTests
    {
        [Fact]
        public async Task Anti_enumeration_status_body_and_message_are_byte_identical_for_existing_and_non_existing_accounts()
        {
            using var harness = new CheckoutTestHarness();

            var activePendingEmail = "sec.pending@singular.com.br";
            var activeDoneEmail = "sec.active@singular.com.br";
            var inactiveEmail = "sec.inactive@singular.com.br";
            var nonExistingEmail = "sec.missing@singular.com.br";

            await CreateUserAsync(harness, activePendingEmail, isActive: true, mustChangePassword: true);
            await CreateUserAsync(harness, activeDoneEmail, isActive: true, mustChangePassword: false);
            await CreateUserAsync(harness, inactiveEmail, isActive: false, mustChangePassword: true);

            using var cache = new MemoryCache(new MemoryCacheOptions());
            var rateLimiter = new EmailRateLimiter(cache);
            var bgJobs = new RecordingBackgroundJobClient();

            var firstAccessController = new UsersFirstAccessController(
                harness.ProvisioningService,
                harness.UserManager,
                rateLimiter,
                bgJobs,
                new CapturingLogger<UsersFirstAccessController>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var passwordResetController = new PasswordResetController(
                rateLimiter,
                bgJobs,
                new CapturingLogger<PasswordResetController>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            // (a1) POST /api/v1/users/first-access/resend
            var resendResults = new[] { activePendingEmail, activeDoneEmail, inactiveEmail, nonExistingEmail }
                .Select(email => Assert.IsType<OkObjectResult>(
                    firstAccessController.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = email })))
                .ToArray();

            var baselineResendJson = JsonSerializer.Serialize(resendResults[0].Value);
            foreach (var r in resendResults)
            {
                Assert.Equal(StatusCodes.Status200OK, r.StatusCode);
                Assert.Equal(baselineResendJson, JsonSerializer.Serialize(r.Value));
            }

            // (a2) POST /api/v1/users/forgot-password
            var forgotResults = new[] { activePendingEmail, activeDoneEmail, inactiveEmail, nonExistingEmail }
                .Select(email => Assert.IsType<OkObjectResult>(
                    passwordResetController.ForgotPassword(new ForgotPasswordRequest { Email = email })))
                .ToArray();

            var baselineForgotJson = JsonSerializer.Serialize(forgotResults[0].Value);
            foreach (var r in forgotResults)
            {
                Assert.Equal(StatusCodes.Status200OK, r.StatusCode);
                Assert.Equal(baselineForgotJson, JsonSerializer.Serialize(r.Value));
            }

            // (a3) POST /api/v1/users/complete-first-access: conta inexistente vs token inválido em conta existente -> corpo idêntico
            var completeMissing = Assert.IsType<BadRequestObjectResult>(
                await firstAccessController.CompleteFirstAccess(new CompleteFirstAccessRequest
                {
                    Email = nonExistingEmail,
                    Token = "CfDJ8invalidtokenpayload12345678901234567890==",
                    NewPassword = "Singular@2026"
                }));
            var completeInvalidToken = Assert.IsType<BadRequestObjectResult>(
                await firstAccessController.CompleteFirstAccess(new CompleteFirstAccessRequest
                {
                    Email = activePendingEmail,
                    Token = "CfDJ8invalidtokenpayload12345678901234567890==",
                    NewPassword = "Singular@2026"
                }));
            Assert.Equal(completeMissing.StatusCode, completeInvalidToken.StatusCode);
            Assert.Equal(JsonSerializer.Serialize(completeMissing.Value), JsonSerializer.Serialize(completeInvalidToken.Value));

            // (a4) POST /api/v1/users/reset-password-with-token: conta inexistente vs token inválido em conta existente -> corpo idêntico
            var resetMissing = Assert.IsType<BadRequestObjectResult>(
                await passwordResetController.ResetPasswordWithToken(
                    new ResetPasswordWithTokenRequest
                    {
                        Email = nonExistingEmail,
                        Token = "CfDJ8invalidtokenpayload12345678901234567890==",
                        NewPassword = "Singular@2026"
                    },
                    harness.UserManager));
            var resetInvalidToken = Assert.IsType<BadRequestObjectResult>(
                await passwordResetController.ResetPasswordWithToken(
                    new ResetPasswordWithTokenRequest
                    {
                        Email = activeDoneEmail,
                        Token = "CfDJ8invalidtokenpayload12345678901234567890==",
                        NewPassword = "Singular@2026"
                    },
                    harness.UserManager));
            Assert.Equal(resetMissing.StatusCode, resetInvalidToken.StatusCode);
            Assert.Equal(JsonSerializer.Serialize(resetMissing.Value), JsonSerializer.Serialize(resetInvalidToken.Value));
        }

        [Fact]
        public async Task No_token_plaintext_email_or_password_leaks_in_logs_error_responses_or_audit_rows_across_all_four_endpoints()
        {
            using var harness = new CheckoutTestHarness();

            const string email1 = "privacidade.um@singular.com.br";
            const string email2 = "privacidade.dois@singular.com.br";
            const string secretPassword = "S3nha!SuperSecreta99";
            const string weakPassword = "fraca";
            const string fakeBadToken = "CfDJ8FakeSecretTokenValue0123456789abcdef0123456789==";

            var pendingUser = await CreateUserAsync(harness, email1, isActive: true, mustChangePassword: true);
            var activeUser = await CreateUserAsync(harness, email2, isActive: true, mustChangePassword: false);

            var validFirstAccessToken = await harness.UserManager.GeneratePasswordResetTokenAsync(pendingUser);
            var validResetToken = await harness.UserManager.GeneratePasswordResetTokenAsync(activeUser);

            using var cache = new MemoryCache(new MemoryCacheOptions());
            var rateLimiter = new EmailRateLimiter(cache);
            var bgJobs = new RecordingBackgroundJobClient();

            var firstAccessLogger = new SingularSystem.Tests.Checkout.CapturingLogger<UsersFirstAccessController>();
            var passwordResetLogger = new SingularSystem.Tests.Checkout.CapturingLogger<PasswordResetController>();
            var jobLogger = new SingularSystem.Tests.Checkout.CapturingLogger<PublicAccountEmailJob>();

            var firstAccessController = new UsersFirstAccessController(
                harness.ProvisioningService,
                harness.UserManager,
                rateLimiter,
                bgJobs,
                firstAccessLogger)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var passwordResetController = new PasswordResetController(
                rateLimiter,
                bgJobs,
                passwordResetLogger)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var publicJob = new PublicAccountEmailJob(
                harness.UserManager,
                harness.ProvisioningService,
                harness.Scheduler,
                jobLogger);

            var capturedResponses = new List<string>();

            // 1. first-access/resend: 200, 400 (inválido) e 429 (rate-limit)
            capturedResponses.Add(SerializeResult(firstAccessController.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = "nao-e-email" })));
            for (var i = 0; i < 4; i++)
            {
                capturedResponses.Add(SerializeResult(firstAccessController.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = email1 })));
            }
            await publicJob.ExecuteAsync(email1, PublicAccountEmailType.FirstAccessResend, CancellationToken.None);

            // 2. forgot-password: 200, 400 (inválido) e 429 (rate-limit)
            capturedResponses.Add(SerializeResult(passwordResetController.ForgotPassword(new ForgotPasswordRequest { Email = "invalido" })));
            for (var i = 0; i < 4; i++)
            {
                capturedResponses.Add(SerializeResult(passwordResetController.ForgotPassword(new ForgotPasswordRequest { Email = email2 })));
            }
            await publicJob.ExecuteAsync(email2, PublicAccountEmailType.PasswordReset, CancellationToken.None);

            // Processa os e-mails enfileirados para gerar registros de auditoria em _db.Logs
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true);

            // 3. complete-first-access: 400 ausente, 400 token inválido, 400 senha fraca, 200 sucesso
            capturedResponses.Add(SerializeResult(await firstAccessController.CompleteFirstAccess(new CompleteFirstAccessRequest { Email = email1, Token = "", NewPassword = secretPassword })));
            capturedResponses.Add(SerializeResult(await firstAccessController.CompleteFirstAccess(new CompleteFirstAccessRequest { Email = email1, Token = fakeBadToken, NewPassword = secretPassword })));
            // Regera token após PublicAccountEmailJob ter rotacionado o SecurityStamp
            validFirstAccessToken = await harness.UserManager.GeneratePasswordResetTokenAsync(pendingUser);
            capturedResponses.Add(SerializeResult(await firstAccessController.CompleteFirstAccess(new CompleteFirstAccessRequest { Email = email1, Token = validFirstAccessToken, NewPassword = weakPassword })));
            capturedResponses.Add(SerializeResult(await firstAccessController.CompleteFirstAccess(new CompleteFirstAccessRequest { Email = email1, Token = validFirstAccessToken, NewPassword = secretPassword })));

            // 4. reset-password-with-token: 400 ausente, 400 token inválido, 400 senha fraca, 200 sucesso
            capturedResponses.Add(SerializeResult(await passwordResetController.ResetPasswordWithToken(new ResetPasswordWithTokenRequest { Email = email2, Token = "", NewPassword = secretPassword }, harness.UserManager)));
            capturedResponses.Add(SerializeResult(await passwordResetController.ResetPasswordWithToken(new ResetPasswordWithTokenRequest { Email = email2, Token = fakeBadToken, NewPassword = secretPassword }, harness.UserManager)));
            capturedResponses.Add(SerializeResult(await passwordResetController.ResetPasswordWithToken(new ResetPasswordWithTokenRequest { Email = email2, Token = validResetToken, NewPassword = weakPassword }, harness.UserManager)));
            capturedResponses.Add(SerializeResult(await passwordResetController.ResetPasswordWithToken(new ResetPasswordWithTokenRequest { Email = email2, Token = validResetToken, NewPassword = secretPassword }, harness.UserManager)));

            // Coleta todas as superfícies auditáveis: logs dos controllers, job, email job, respostas HTTP e tabela Logs
            var dbLogs = await harness.Db.Logs.AsNoTracking().ToListAsync();
            var allObservedArtifacts = new List<string>();
            allObservedArtifacts.AddRange(firstAccessLogger.Messages);
            allObservedArtifacts.AddRange(passwordResetLogger.Messages);
            allObservedArtifacts.AddRange(jobLogger.Messages);
            allObservedArtifacts.AddRange(harness.EmailJobLogger.Messages);
            allObservedArtifacts.AddRange(harness.ProvisioningLogger.Messages);
            allObservedArtifacts.AddRange(capturedResponses);
            allObservedArtifacts.AddRange(dbLogs.Select(l => $"{l.Action} | {l.Message} | {l.Details}"));

            var secretsThatMustNeverAppear = new[]
            {
                email1,
                email2,
                secretPassword,
                fakeBadToken,
                validFirstAccessToken,
                validResetToken
            };

            foreach (var artifact in allObservedArtifacts)
            {
                foreach (var secret in secretsThatMustNeverAppear)
                {
                    Assert.DoesNotContain(secret, artifact, StringComparison.OrdinalIgnoreCase);
                }
            }

            Assert.NotEmpty(firstAccessLogger.Messages);
            Assert.NotEmpty(passwordResetLogger.Messages);
            Assert.NotEmpty(jobLogger.Messages);
            Assert.NotEmpty(dbLogs);
        }

        private static async Task<ApplicationUser> CreateUserAsync(
            CheckoutTestHarness harness,
            string email,
            bool isActive,
            bool mustChangePassword)
        {
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid().ToString(),
                UserName = email,
                Email = email,
                FullName = "Usuario Revisao Seguranca",
                IsActive = isActive,
                MustChangePassword = mustChangePassword,
                EmailConfirmed = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            var res = await harness.UserManager.CreateAsync(user, "Init#1234");
            Assert.True(res.Succeeded, string.Join("; ", res.Errors.Select(e => e.Description)));
            return user;
        }

        private static string SerializeResult(IActionResult actionResult) =>
            actionResult is ObjectResult obj ? JsonSerializer.Serialize(obj.Value) : actionResult.GetType().Name;
    }
}
