using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SingularSystem.Configuration;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 12.2: Teste de fumaça de boot end-to-end do Módulo 4.
    /// Valida fail-fast no boot quando <c>Checkout:Kiwify:WebhookToken</c> está ausente,
    /// e valida HTTP 200/400/401/413 no endpoint real <c>POST /api/v1/integrations/checkout/webhook</c>.
    /// Validates: Requirements 2.5, 2.6, 1.1–1.8
    /// </summary>
    public sealed class CheckoutBootSmokeTests
    {
        [Fact]
        public void Backend_aborts_before_listening_with_exit_code_1_when_kiwify_webhook_token_is_missing()
        {
            var dllPath = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory,
                "..", "..", "..", "..",
                "SingularSystem", "bin", "Debug", "net8.0", "SingularSystem.dll"));

            if (!System.IO.File.Exists(dllPath))
            {
                dllPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "SingularSystem.dll"));
            }

            Assert.True(System.IO.File.Exists(dllPath), $"SingularSystem.dll not found at {dllPath}");

            var startInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"\"{dllPath}\"",
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            // Fornece todas as demais variáveis válidas, deixando APENAS Checkout:Kiwify:WebhookToken vazio
            startInfo.EnvironmentVariables["ASPNETCORE_ENVIRONMENT"] = "Production";
            startInfo.EnvironmentVariables["ConnectionStrings__DefaultConnection"] = "Server=localhost;Database=SingularTest;";
            startInfo.EnvironmentVariables["JWTSecret"] = "a_very_secret_key_32_bytes_long_minimum!";
            startInfo.EnvironmentVariables["S3BucketAccessKey"] = "AKIAEXAMPLEKEY123";
            startInfo.EnvironmentVariables["S3BucketSecretKey"] = "SECRETKEYEXAMPLE1234567890";
            startInfo.EnvironmentVariables["S3BucketName"] = "test-bucket";
            startInfo.EnvironmentVariables["S3SignedDocumentsBucketName"] = "test-signed-bucket";
            startInfo.EnvironmentVariables["NeckSign__BaseUrl"] = "https://api.necksign.com";
            startInfo.EnvironmentVariables["NeckSign__ApiKey"] = "necksign_key_123";
            startInfo.EnvironmentVariables["NeckSign__WebhookSecret"] = "whsec_123";
            startInfo.EnvironmentVariables["NeckSign__WebhookUrl"] = "https://app.singularsystem.com.br/api/v1/necksign/webhook";
            startInfo.EnvironmentVariables["Smtp__Host"] = "smtp.test.com";
            startInfo.EnvironmentVariables["Smtp__Port"] = "587";
            startInfo.EnvironmentVariables["Smtp__Username"] = "smtp_user";
            startInfo.EnvironmentVariables["Smtp__Password"] = "smtp_pass";
            startInfo.EnvironmentVariables["Smtp__FromAddress"] = "noreply@singularsystem.com.br";
            startInfo.EnvironmentVariables["IntegrationSettings__ApiKey"] = "test_integration_key_123";
            startInfo.EnvironmentVariables["PublicValidation__BaseUrl"] = "https://app.singularsystem.com.br";
            startInfo.EnvironmentVariables["Checkout__Kiwify__WebhookToken"] = "";

            using var process = Process.Start(startInfo)!;
            var stderr = process.StandardError.ReadToEnd();
            _ = process.StandardOutput.ReadToEnd();
            process.WaitForExit(15000);

            Assert.True(process.HasExited, "Process should have exited immediately when Checkout:Kiwify:WebhookToken is missing.");
            Assert.Equal(1, process.ExitCode);
            Assert.Contains("Checkout:Kiwify:WebhookToken", stderr);
        }

        [Fact]
        public async Task Checkout_webhook_endpoint_boots_with_valid_config_and_returns_200_400_401_413()
        {
            const string webhookToken = "kiwify-token-de-teste";

            var configDict = new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=localhost;Database=SingularTest;",
                ["JWTSecret"] = "a_very_secret_key_32_bytes_long_minimum!",
                ["JwtIssuer"] = "SingularSystem",
                ["JwtAudience"] = "SingularSystem",
                ["S3BucketAccessKey"] = "AKIAEXAMPLEKEY123",
                ["S3BucketSecretKey"] = "SECRETKEYEXAMPLE1234567890",
                ["S3BucketName"] = "test-bucket",
                ["S3SignedDocumentsBucketName"] = "test-signed-bucket",
                ["NeckSign:BaseUrl"] = "https://api.necksign.com",
                ["NeckSign:ApiKey"] = "necksign_key_123",
                ["NeckSign:WebhookSecret"] = "whsec_123",
                ["NeckSign:WebhookUrl"] = "https://app.singularsystem.com.br/api/v1/necksign/webhook",
                ["Smtp:Host"] = "smtp.test.com",
                ["Smtp:Port"] = "587",
                ["Smtp:Username"] = "smtp_user",
                ["Smtp:Password"] = "smtp_pass",
                ["Smtp:FromAddress"] = "noreply@singularsystem.com.br",
                ["IntegrationSettings:ApiKey"] = "test_integration_key_123",
                ["PublicValidation:BaseUrl"] = "https://app.singularsystem.com.br",
                ["Checkout:Kiwify:WebhookToken"] = webhookToken,
                ["Checkout:Kiwify:SignatureParam"] = "signature",
                ["Checkout:Kiwify:HmacAlgorithm"] = "SHA1",
                ["Checkout:Greenn:WebhookToken"] = "greenn-token-de-teste"
            };

            var cfg = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();
            Assert.True(ConfigValidator.Validate(cfg).IsValid);
            Assert.True(CheckoutStartupValidator.TryValidate(cfg, out _));

            using var harness = new CheckoutTestHarness();

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
            builder.Configuration.AddInMemoryCollection(configDict);
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");

            builder.Services.Configure<CheckoutOptions>(builder.Configuration.GetSection(CheckoutOptions.SectionName));
            builder.Services.AddSingleton(harness.Db);
            builder.Services.AddSingleton<ICheckoutGatewayAdapter>(harness.Adapter);
            builder.Services.AddSingleton<ICheckoutGatewayAdapter>(harness.GreennAdapter);
            builder.Services.AddSingleton<ICheckoutGatewayAdapterSelector>(harness.AdapterSelector);
            builder.Services.AddSingleton<ICheckoutAuditTrailService>(harness.AuditTrail);
            builder.Services.AddSingleton<ICheckoutJobScheduler>(harness.Scheduler);
            builder.Services.AddControllers()
                .AddApplicationPart(typeof(CheckoutWebhookController).Assembly);

            var app = builder.Build();
            app.MapControllers();
            await app.StartAsync();

            try
            {
                var baseUri = new Uri(app.Urls.First());
                using var http = new HttpClient { BaseAddress = baseUri };

                // 1. 200 OK com vetor oficial do Kiwify
                const string officialBody =
                    "{\"order_id\":\"9b1c2d3e-0000-4000-8000-000000000001\",\"order_status\":\"paid\",\"webhook_event_type\":\"order_approved\"}";
                const string officialSig = "bf18f352a4f981b91dfa3f6d8742a81080ab8c86";

                var okResp = await http.PostAsync(
                    $"/api/v1/integrations/checkout/webhook?signature={officialSig}",
                    new StringContent(officialBody, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

                // 2. 401 Unauthorized com assinatura inválida
                var unauthResp = await http.PostAsync(
                    "/api/v1/integrations/checkout/webhook?signature=0000000000000000000000000000000000000000",
                    new StringContent(officialBody, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

                // 3. 400 Bad Request com JSON malformado mas assinatura válida
                const string malformedBody = "{malformed-json";
                var malformedSig = KiwifyGatewayAdapter.ComputeSignatureHex(Encoding.UTF8.GetBytes(malformedBody), webhookToken);
                var badReqResp = await http.PostAsync(
                    $"/api/v1/integrations/checkout/webhook?signature={malformedSig}",
                    new StringContent(malformedBody, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.BadRequest, badReqResp.StatusCode);

                // 4. 413 Payload Too Large com corpo > 1 MB
                var oversizedBytes = new byte[CheckoutWebhookController.MaxPayloadBytes + 1];
                Array.Fill(oversizedBytes, (byte)'x');
                var oversizedContent = new ByteArrayContent(oversizedBytes);
                oversizedContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                var tooLargeResp = await http.PostAsync(
                    "/api/v1/integrations/checkout/webhook?signature=0000000000000000000000000000000000000000",
                    oversizedContent);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLargeResp.StatusCode);
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
    }
}
