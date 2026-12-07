using System;
using System.Linq;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using SingularSystem.Controllers;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.FirstAccess
{
    public sealed class PublicAccountEmailJobResendPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _counter;

        public void Dispose() => _harness.Dispose();

        // Feature: modulo-4-frontend-checkout-primeiro-acesso, Property 8: Reenvio público sempre enfileira 1 execução do job; o job só envia para conta elegível
        // Validates: Requirements 4.2, 4.3, 4.4
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ResendAccountCaseArb) })]
        public Property Public_resend_always_enqueues_one_job_and_job_sends_only_when_eligible(ResendAccountCase scenario)
        {
            var seq = Interlocked.Increment(ref _counter);
            var email = $"{scenario.EmailLocal}{seq}@{scenario.EmailDomain}";
            var normalizedEmail = email.Trim().ToLowerInvariant();

            // Parte 1: Controller sem UserManager nem DbContext sempre responde HTTP 200 fixo e enfileira 1 job
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var rateLimiter = new EmailRateLimiter(cache);
            var bgJobs = new RecordingBackgroundJobClient();
            var controllerLogger = new CapturingLogger<UsersFirstAccessController>();

            var controller = new UsersFirstAccessController(rateLimiter, bgJobs, controllerLogger)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var actionResult = controller.FirstAccessResendPublic(new FirstAccessResendPublicRequest { Email = email });
            if (actionResult is not OkObjectResult ok || ok.StatusCode != StatusCodes.Status200OK)
            {
                return false.ToProperty().Label("Controller não devolveu HTTP 200.");
            }

            if (ok.Value is not ApiResponse<object> body ||
                !body.Success ||
                body.Message != UsersFirstAccessController.PublicResendFixedMessage)
            {
                return false.ToProperty().Label("Corpo/mensagem do controller diverge do contrato fixo.");
            }

            if (bgJobs.CountPublicAccountEmailJobs(PublicAccountEmailType.FirstAccessResend) != 1 ||
                bgJobs.CreatedJobs.Count != 1)
            {
                return false.ToProperty().Label($"Esperava 1 job FirstAccessResend, obteve {bgJobs.CreatedJobs.Count}.");
            }

            // Parte 2: Execução do PublicAccountEmailJob frente ao estado gerado da conta
            string? initialStamp = null;
            string? userId = null;

            if (scenario.AccountExists)
            {
                var user = new ApplicationUser
                {
                    Id = Guid.NewGuid().ToString(),
                    UserName = normalizedEmail,
                    Email = normalizedEmail,
                    FullName = "Cliente Teste",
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
                userId = user.Id;
                initialStamp = user.SecurityStamp;
            }

            _harness.Scheduler.EnqueuedEmails.Clear();
            var jobLogger = new CapturingLogger<PublicAccountEmailJob>();
            var job = new PublicAccountEmailJob(
                _harness.UserManager,
                _harness.ProvisioningService,
                _harness.Scheduler,
                jobLogger);

            job.ExecuteAsync(normalizedEmail, PublicAccountEmailType.FirstAccessResend, CancellationToken.None)
                .GetAwaiter().GetResult();

            var eligible = scenario.AccountExists && scenario.IsActive && scenario.MustChangePassword;

            if (eligible)
            {
                var sentCount = _harness.Scheduler.EnqueuedEmails.Count;
                var isResendType = sentCount == 1 &&
                    _harness.Scheduler.EnqueuedEmails[0].EmailType == CheckoutEmailType.ResendFirstAccess;

                return isResendType.ToProperty()
                    .Label($"Conta elegível deveria enfileirar 1 ResendFirstAccess; enfileirou {sentCount}.");
            }

            var noEmailSent = _harness.Scheduler.EnqueuedEmails.Count == 0;
            var stampPreserved = true;
            if (userId is not null)
            {
                var reloaded = _harness.UserManager.FindByIdAsync(userId).GetAwaiter().GetResult();
                stampPreserved = reloaded is not null && reloaded.SecurityStamp == initialStamp;
            }

            return (noEmailSent && stampPreserved).ToProperty()
                .Label($"Conta inelegível (exists={scenario.AccountExists}, active={scenario.IsActive}, mustChange={scenario.MustChangePassword}): emails={_harness.Scheduler.EnqueuedEmails.Count}, stampPreserved={stampPreserved}.");
        }

        public sealed record ResendAccountCase(
            string EmailLocal,
            string EmailDomain,
            bool AccountExists,
            bool IsActive,
            bool MustChangePassword);

        public static class ResendAccountCaseArb
        {
            private static readonly char[] LowerChars = "abcdefghijklmnopqrstuvwxyz".ToCharArray();

            public static Arbitrary<ResendAccountCase> Arbitrary()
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
                          select new ResendAccountCase(local, domain, exists, isActive, mustChange);

                return gen.ToArbitrary();
            }
        }
    }
}
