using System;
using System.Threading.Tasks;
using SingularSystem.Configuration;
using SingularSystem.Jobs;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.Email
{
    public sealed class PasswordResetEmailUnitTests
    {
        [Fact]
        public void PasswordReset_template_renders_ptBr_Singular_link_without_legacy_brand()
        {
            var service = new CheckoutEmailService(new CheckoutOptions
            {
                FrontendUrl = "https://app.singularsystem.com.br",
                TokenLifetimeHours = 12
            });

            var rendered = service.Render(new CheckoutEmailDispatchRequest(
                Gateway: "Kiwify",
                ExternalOrderId: "pwreset-user-1",
                EmailType: CheckoutEmailType.PasswordReset,
                RecipientEmail: "maria@escola.com.br",
                RecipientName: "Maria Clara",
                FirstAccessToken: "tok+abc/123==",
                ResendNonce: Guid.NewGuid().ToString("N")));

            Assert.Contains("Singular System", rendered.Subject);
            Assert.Contains("https://app.singularsystem.com.br/recuperar-senha/redefinir?token=tok%2Babc%2F123%3D%3D&amp;email=maria%40escola.com.br", rendered.HtmlBody);
            Assert.Contains("12 horas", rendered.HtmlBody);
            var legacyTerm = "ip" + "aags";
            Assert.DoesNotContain(legacyTerm, rendered.Subject, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(legacyTerm, rendered.HtmlBody, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Render_throws_ArgumentOutOfRangeException_for_unknown_email_type()
        {
            var service = new CheckoutEmailService(new CheckoutOptions());
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                service.Render(new CheckoutEmailDispatchRequest(
                    Gateway: "Kiwify",
                    ExternalOrderId: "ord-1",
                    EmailType: (CheckoutEmailType)999,
                    RecipientEmail: "a@b.com",
                    RecipientName: "A")));
        }

        [Fact]
        public async Task Consecutive_password_reset_requests_send_twice_while_same_nonce_replay_is_deduplicated()
        {
            using var harness = new CheckoutTestHarness();
            var orderId = "pwreset-opaque-user-42";

            var req1 = new CheckoutEmailDispatchRequest(
                Gateway: "Kiwify",
                ExternalOrderId: orderId,
                EmailType: CheckoutEmailType.PasswordReset,
                RecipientEmail: "cliente@exemplo.com",
                RecipientName: "Cliente",
                FirstAccessToken: "tok-1",
                ResendNonce: "nonce-aaa-111");

            var req2 = new CheckoutEmailDispatchRequest(
                Gateway: "Kiwify",
                ExternalOrderId: orderId,
                EmailType: CheckoutEmailType.PasswordReset,
                RecipientEmail: "cliente@exemplo.com",
                RecipientName: "Cliente",
                FirstAccessToken: "tok-2",
                ResendNonce: "nonce-bbb-222");

            await harness.EmailJob.ExecuteAsync(req1);
            await harness.EmailJob.ExecuteAsync(req2);
            // Replay do mesmo job (mesmo nonce)
            await harness.EmailJob.ExecuteAsync(req1);

            Assert.Equal(2, harness.EmailService.SentEmails.Count);
        }
    }
}
