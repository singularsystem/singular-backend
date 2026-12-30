using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Controllers;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Jobs;
using SingularSystem.Security;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    public sealed class CheckoutEmailPropertyTests
    {
        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 16: Falha de e-mail nunca muta estado commitado
        // Validates: Requirements 5.6, 6.5, 9.4
        [Property(MaxTest = 100)]
        public Property Terminal_email_failure_never_reverts_committed_provisioning_and_logs_correlated_failure(PositiveInt seed)
        {
            using var harness = new CheckoutTestHarness();
            harness.EmailService.AlwaysFail = true;

            var orderId = $"ord-emailfail-{seed.Get}";
            var email = $"emailfail{seed.Get}@exemplo.com";

            harness.SendSignedWebhookAsync(new
            {
                order_id = orderId,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = "Gabriel Santos" },
                Product = new { product_id = "kiwify-plan-standard" }
            }).GetAwaiter().GetResult();

            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true).GetAwaiter().GetResult();

            // Estado commitado permanece integralmente intacto
            var userIntact = harness.Db.Users.AsNoTracking().Count(u => u.Email == email) == 1;
            var subIntact = harness.Db.PlanSubscriptions.AsNoTracking().Count(s => s.ExternalPaymentId == orderId && s.Status == SubscriptionStatus.Active) == 1;
            var idempotencyIntact = harness.Db.ProcessedCheckoutEvents.AsNoTracking().Count(p => p.ExternalOrderId == orderId) == 1;

            // Falha terminante registrada correlacionada por ExternalOrderId
            var terminalLog = harness.Db.Logs.AsNoTracking().Any(l =>
                l.EntityType == CheckoutAuditTrailService.CategoryEmailTerminalFailure &&
                l.Message.Contains(orderId));

            // Req 9.4: falha de e-mail NÃO dispara alerta interno de provisionamento
            var noInternalAlert = harness.Scheduler.EnqueuedAlerts.Count == 0;

            return (userIntact && subIntact && idempotencyIntact && terminalLog && noInternalAlert)
                .ToProperty()
                .Label($"user={userIntact}, sub={subIntact}, idem={idempotencyIntact}, termLog={terminalLog}, noAlert={noInternalAlert}");
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 17: Reenvio de e-mail não reprovisiona
        // Validates: Requirements 5.5, 5.8
        [Property(MaxTest = 100)]
        public Property Resend_first_access_generates_fresh_token_and_enqueues_email_without_reprovisioning(PositiveInt seed)
        {
            using var harness = new CheckoutTestHarness();
            var orderId = $"ord-resend-{seed.Get}";
            var email = $"resend{seed.Get}@exemplo.com";

            harness.SendSignedWebhookAsync(new
            {
                order_id = orderId,
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = "Camila Rocha" },
                Product = new { product_id = "kiwify-plan-standard" }
            }).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true).GetAwaiter().GetResult();

            var user = harness.Db.Users.AsNoTracking().Single();
            var initialUsers = harness.Db.Users.AsNoTracking().Count();
            var initialSubs = harness.Db.PlanSubscriptions.AsNoTracking().Count();
            var initialProcessed = harness.Db.ProcessedCheckoutEvents.AsNoTracking().Count();
            var initialEmailsEnqueued = harness.Scheduler.EnqueuedEmails.Count;

            var controller = new UsersFirstAccessController(harness.ProvisioningService, harness.UserManager);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, user.Id),
                        new Claim(ClaimTypes.Email, email),
                        new Claim(ClaimTypes.Role, "AutonomousProfessional")
                    }, "TestAuth"))
                }
            };

            var resp = controller.ResendFirstAccess(null, CancellationToken.None).GetAwaiter().GetResult();

            var is200 = resp is OkObjectResult;
            var countsUnchanged = harness.Db.Users.AsNoTracking().Count() == initialUsers
                && harness.Db.PlanSubscriptions.AsNoTracking().Count() == initialSubs
                && harness.Db.ProcessedCheckoutEvents.AsNoTracking().Count() == initialProcessed;

            var newEmailEnqueued = harness.Scheduler.EnqueuedEmails.Count == initialEmailsEnqueued + 1
                && harness.Scheduler.EnqueuedEmails[^1].EmailType == CheckoutEmailType.ResendFirstAccess
                && !string.IsNullOrWhiteSpace(harness.Scheduler.EnqueuedEmails[^1].FirstAccessToken);

            return (is200 && countsUnchanged && newEmailEnqueued)
                .ToProperty()
                .Label($"200={is200}, countsUnchanged={countsUnchanged}, newEmail={newEmailEnqueued}");
        }

        // Task 10.5: Formato do link de primeiro acesso e conteúdo dos 5 templates (sem branding legado)
        [Fact]
        public void Templates_have_exact_first_access_link_neutral_branding_and_upgrade_quotas()
        {
            var svc = new CheckoutEmailService(new Configuration.CheckoutOptions
            {
                FrontendUrl = "https://app.singularsystem.com.br",
                TokenLifetimeHours = 24
            });

            var token = "CfDJ8+Test/Token=123";
            var email = "prof@singularsystem.com.br";
            var link = svc.BuildFirstAccessLink(token, email);

            Assert.Equal(
                $"https://app.singularsystem.com.br/primeiro-acesso?token={Uri.EscapeDataString(token)}&email={Uri.EscapeDataString(email)}",
                link);

            var allRequests = new[]
            {
                new CheckoutEmailDispatchRequest("Kiwify", "ord-1", CheckoutEmailType.Welcome, email, "Maria", "Standard", DateTime.UtcNow, 5, 0, token),
                new CheckoutEmailDispatchRequest("Kiwify", "ord-2", CheckoutEmailType.UpgradeConfirmation, email, "Maria", "Empresa", DateTime.UtcNow, 0, 15),
                new CheckoutEmailDispatchRequest("Kiwify", "ord-3", CheckoutEmailType.Suspension, email, "Maria", "Empresa", SuspensionReason: "Estorno"),
                new CheckoutEmailDispatchRequest("Kiwify", "ord-4", CheckoutEmailType.Reactivation, email, "Maria", "Empresa", DateTime.UtcNow, 0, 15),
                new CheckoutEmailDispatchRequest("Kiwify", "ord-5", CheckoutEmailType.ResendFirstAccess, email, "Maria", "Standard", FirstAccessToken: token, ResendNonce: "n1")
            };

            foreach (var req in allRequests)
            {
                var rendered = svc.Render(req);
                Assert.Contains("Singular System", rendered.HtmlBody);
                Assert.DoesNotContain("Prefeitura", rendered.HtmlBody, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Secretaria Municipal", rendered.HtmlBody, StringComparison.OrdinalIgnoreCase);
            }

            var welcome = svc.Render(allRequests[0]);
            Assert.Contains("/primeiro-acesso?token=", welcome.HtmlBody);
            Assert.Contains("24 horas", welcome.HtmlBody);
            Assert.Contains("uso único", welcome.HtmlBody);

            var upgrade = svc.Render(allRequests[1]);
            Assert.Contains("Empresa", upgrade.HtmlBody);
            Assert.Contains("Ilimitado", upgrade.HtmlBody);
            Assert.Contains("Até 15", upgrade.HtmlBody);
        }

        // Task 10.5: Política Polly com backoff exato 30/60/120/240/480 segundos (clock fake)
        [Fact]
        public async Task Polly_email_retry_policy_uses_exact_exponential_backoff_30_60_120_240_480()
        {
            using var harness = new CheckoutTestHarness();
            harness.EmailService.AlwaysFail = true;

            var observedDelays = new List<double>();
            harness.EmailJob.OnRetryDelayScheduled = delay => observedDelays.Add(delay.TotalSeconds);
            harness.EmailJob.SkipRealDelayForTesting = true;

            await harness.EmailJob.ExecuteAsync(new CheckoutEmailDispatchRequest(
                Gateway: "Kiwify",
                ExternalOrderId: "ord-backoff-01",
                EmailType: CheckoutEmailType.Welcome,
                RecipientEmail: "backoff@exemplo.com",
                RecipientName: "Teste Backoff",
                PlanName: "Standard",
                FirstAccessToken: "secret-token-never-logged"));

            // 5 retries com backoff exato: 30s, 60s, 120s, 240s, 480s (total 6 execuções = 1 inicial + 5 retries)
            Assert.Equal(new[] { 30d, 60d, 120d, 240d, 480d }, observedDelays.ToArray());
            Assert.Equal(6, harness.EmailService.AttemptCount);

            // Falha terminante registrada e correlacionada; token NUNCA aparece nos logs
            var logs = await harness.Db.Logs.AsNoTracking().ToListAsync();
            Assert.Contains(logs, l => l.EntityType == CheckoutAuditTrailService.CategoryEmailTerminalFailure && l.Message.Contains("ord-backoff-01"));
            Assert.All(logs, l =>
            {
                Assert.DoesNotContain("secret-token-never-logged", l.Message);
                Assert.DoesNotContain("secret-token-never-logged", l.Details);
            });
        }

        // Task 10.5: Validação de destinatário malformado → zero retries (falha não-transitória)
        [Fact]
        public async Task Malformed_recipient_email_fails_immediately_with_zero_retries()
        {
            using var harness = new CheckoutTestHarness();
            var observedDelays = new List<double>();
            harness.EmailJob.OnRetryDelayScheduled = d => observedDelays.Add(d.TotalSeconds);

            await harness.EmailJob.ExecuteAsync(new CheckoutEmailDispatchRequest(
                Gateway: "Kiwify",
                ExternalOrderId: "ord-bademail-01",
                EmailType: CheckoutEmailType.Welcome,
                RecipientEmail: "not-a-valid-email",
                RecipientName: "Invalido",
                FirstAccessToken: "tok-123"));

            Assert.Empty(observedDelays);
            Assert.Equal(0, harness.EmailService.AttemptCount);
            Assert.Contains(await harness.Db.Logs.AsNoTracking().ToListAsync(),
                l => l.EntityType == CheckoutAuditTrailService.CategoryEmailTerminalFailure && l.Message.Contains("ord-bademail-01"));
        }

        // Task 10.5: Token de primeiro acesso é single-use e autentica com a nova senha (Req 5.4, 5.5, 5.7)
        [Fact]
        public async Task First_access_token_is_single_use_and_rejects_reuse_with_resend_option()
        {
            using var harness = new CheckoutTestHarness();
            var email = "singleuse@exemplo.com";

            await harness.SendSignedWebhookAsync(new
            {
                order_id = "ord-singleuse-01",
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = "Single Use" },
                Product = new { product_id = "kiwify-plan-standard" }
            });
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            var protectedToken = harness.Scheduler.EnqueuedEmails.Single().FirstAccessToken!;
            Assert.StartsWith(CheckoutPayloadProtector.ProtectedTokenPrefix, protectedToken, StringComparison.Ordinal);
            var token = harness.Protector.UnprotectToken(protectedToken);
            var controller = new UsersFirstAccessController(harness.ProvisioningService, harness.UserManager);

            // Primeiro uso -> sucesso, MustChangePassword = false, senha autenticável
            var firstResp = await controller.CompleteFirstAccess(new CompleteFirstAccessRequest
            {
                Email = email,
                Token = token,
                NewPassword = "novaSenha@123"
            });
            Assert.IsType<OkObjectResult>(firstResp);

            var user = await harness.UserManager.FindByEmailAsync(email);
            Assert.NotNull(user);
            Assert.False(user!.MustChangePassword);
            Assert.True(await harness.UserManager.CheckPasswordAsync(user, "novaSenha@123"));

            // Segundo uso com o MESMO token -> rejeitado (single-use)
            var secondResp = await controller.CompleteFirstAccess(new CompleteFirstAccessRequest
            {
                Email = email,
                Token = token,
                NewPassword = "outraSenha@456"
            });
            Assert.IsType<BadRequestObjectResult>(secondResp);
        }
    }
}
