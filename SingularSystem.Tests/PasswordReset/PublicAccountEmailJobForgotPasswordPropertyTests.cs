using System;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using SingularSystem.Tests.FirstAccess;

namespace SingularSystem.Tests.PasswordReset
{
    public sealed class PublicAccountEmailJobForgotPasswordPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _counter;

        public void Dispose() => _harness.Dispose();

        // Feature: modulo-4-frontend-checkout-primeiro-acesso, Property 9: Pedido de redefinição sempre enfileira 1 execução do job; o job envia o e-mail certo conforme o estado da conta
        // Validates: Requirements 9.3, 9.4, 9.5, 9.6
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ForgotPasswordAccountCaseArb) })]
        public Property Forgot_password_always_enqueues_one_job_and_job_dispatches_right_email_by_state(
            ForgotPasswordAccountCase scenario)
        {
            var seq = Interlocked.Increment(ref _counter);
            var email = $"{scenario.EmailLocal}{seq}@{scenario.EmailDomain}";
            var normalizedEmail = email.Trim().ToLowerInvariant();

            // Parte 1: Controller sem UserManager nem DbContext sempre responde HTTP 200 fixo e enfileira 1 job
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var rateLimiter = new EmailRateLimiter(cache);
            var bgJobs = new RecordingBackgroundJobClient();
            var controllerLogger = new CapturingLogger<PasswordResetController>();

            var controller = new PasswordResetController(rateLimiter, bgJobs, controllerLogger)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var actionResult = controller.ForgotPassword(new ForgotPasswordRequest { Email = email });
            if (actionResult is not OkObjectResult ok || ok.StatusCode != StatusCodes.Status200OK)
            {
                return false.ToProperty().Label("Controller não devolveu HTTP 200.");
            }

            if (ok.Value is not ApiResponse<object> body ||
                !body.Success ||
                body.Message != PasswordResetController.ForgotPasswordFixedMessage)
            {
                return false.ToProperty().Label("Corpo/mensagem do controller diverge do contrato fixo.");
            }

            if (bgJobs.CountPublicAccountEmailJobs(PublicAccountEmailType.PasswordReset) != 1 ||
                bgJobs.CreatedJobs.Count != 1)
            {
                return false.ToProperty().Label($"Esperava 1 job PasswordReset, obteve {bgJobs.CreatedJobs.Count}.");
            }

            // Parte 2: Execução do job frente ao estado gerado da conta
            if (scenario.AccountExists)
            {
                var user = new ApplicationUser
                {
                    Id = Guid.NewGuid().ToString(),
                    UserName = normalizedEmail,
                    Email = normalizedEmail,
                    FullName = "Usuario Redefinicao",
                    IsActive = scenario.IsActive,
                    MustChangePassword = scenario.MustChangePassword,
                    EmailConfirmed = true,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                var create = _harness.UserManager.CreateAsync(user, "Init#1234").GetAwaiter().GetResult();
                if (!create.Succeeded)
                {
                    return false.ToProperty().Label("Falha ao criar usuário de teste.");
                }
            }

            _harness.Scheduler.EnqueuedEmails.Clear();
            var jobLogger = new CapturingLogger<PublicAccountEmailJob>();
            var job = new PublicAccountEmailJob(
                _harness.UserManager,
                _harness.ProvisioningService,
                _harness.Scheduler,
                jobLogger);

            job.ExecuteAsync(normalizedEmail, PublicAccountEmailType.PasswordReset, CancellationToken.None)
                .GetAwaiter().GetResult();

            if (!scenario.AccountExists || !scenario.IsActive)
            {
                return (_harness.Scheduler.EnqueuedEmails.Count == 0).ToProperty()
                    .Label($"Conta inexistente/inativa não deve enfileirar e-mail; enfileirou {_harness.Scheduler.EnqueuedEmails.Count}.");
            }

            if (scenario.MustChangePassword)
            {
                var delegated = _harness.Scheduler.EnqueuedEmails.Count == 1 &&
                    _harness.Scheduler.EnqueuedEmails[0].EmailType == CheckoutEmailType.ResendFirstAccess;

                return delegated.ToProperty()
                    .Label($"Conta ativa com MustChangePassword=true deve delegar para ResendFirstAccess; enfileirou {_harness.Scheduler.EnqueuedEmails.Count}.");
            }

            var sentReset = _harness.Scheduler.EnqueuedEmails.Count == 1 &&
                _harness.Scheduler.EnqueuedEmails[0].EmailType == CheckoutEmailType.PasswordReset &&
                !string.IsNullOrWhiteSpace(_harness.Scheduler.EnqueuedEmails[0].ResendNonce) &&
                _harness.Scheduler.EnqueuedEmails[0].ExternalOrderId.StartsWith("pwreset-", StringComparison.Ordinal);

            return sentReset.ToProperty()
                .Label($"Conta ativa com MustChangePassword=false deve enfileirar 1 PasswordReset com nonce e ExternalOrderId opaco.");
        }

        public sealed record ForgotPasswordAccountCase(
            string EmailLocal,
            string EmailDomain,
            bool AccountExists,
            bool IsActive,
            bool MustChangePassword);

        public static class ForgotPasswordAccountCaseArb
        {
            private static readonly char[] LowerChars = "abcdefghijklmnopqrstuvwxyz".ToCharArray();

            public static Arbitrary<ForgotPasswordAccountCase> Arbitrary()
            {
                var localGen = from len in Gen.Choose(4, 10)
                               from chars in Gen.ArrayOf(len, Gen.Elements(LowerChars))
                               select new string(chars);

                var domainGen = Gen.Elements("singular.test", "clinica.com.br", "escola.edu.br");

                var gen = from local in localGen
                          from domain in domainGen
                          from exists in Arb.Default.Bool().Generator
                          from isActive in Arb.Default.Bool().Generator
                          from mustChange in Arb.Default.Bool().Generator
                          select new ForgotPasswordAccountCase(local, domain, exists, isActive, mustChange);

                return gen.ToArbitrary();
            }
        }
    }
}
