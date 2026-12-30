using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Jobs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Security;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    internal sealed class TestRoleAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "TestRoleScheme";
        public const string RoleHeader = "X-Test-Role";
        public const string UserIdHeader = "X-Test-UserId";

        public TestRoleAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(RoleHeader, out var roleValues))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var role = roleValues.ToString();
            var userId = Request.Headers.TryGetValue(UserIdHeader, out var uid)
                ? uid.ToString()
                : Guid.NewGuid().ToString();

            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Role, role)
            };
            var identity = new ClaimsIdentity(claims, SchemeName);
            var principal = new ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    public sealed class CheckoutAuditAndPiiPropertyTests
    {
        private static readonly Regex MaskedEmailRegex = new(@"^.{2}\*\*\*@[^*]+$", RegexOptions.Compiled);

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 18: PII e token irrecuperáveis em logs e máscaras
        // Validates: Requirements 2.5, 8.6, 10.3, 10.5
        [Property(MaxTest = 100)]
        public Property Pii_masking_matches_contract_and_tokens_and_secrets_never_appear_in_logs(PositiveInt seed)
        {
            var localPart = $"usuario{seed.Get}teste";
            var domain = $"clinica{seed.Get % 20}.com.br";
            var email = $"{localPart}@{domain}";
            var fullName = $"Maria Clara Oliveira{seed.Get % 10}";
            var firstAccessToken = $"CfDJ8FirstAccessToken{seed.Get:D8}SecretXYZ";
            var webhookSecret = $"kw-secret-{seed.Get:D6}-supersecret";

            // 1. E-mail mascarado = 2 primeiros chars + ***@domínio (sem local part completo)
            var maskedEmail = CheckoutPiiMasker.MaskEmail(email);
            var emailMatchesPattern = MaskedEmailRegex.IsMatch(maskedEmail);
            var emailHidesLocal = !maskedEmail.Contains(localPart, StringComparison.Ordinal);

            // 2. Nome completo mascarado = primeiro nome + iniciais dos demais
            var maskedName = CheckoutPiiMasker.MaskFullName(fullName);
            var nameMatches = maskedName == "Maria C. O.";

            // 3. Sanitização de logs remove integralmente token (completo/parcial) e segredo
            var rawLogInput = $"Falha ao enviar para {email} com token={firstAccessToken} e secret={webhookSecret}";
            var sanitizedLog = CheckoutPiiMasker.SanitizeForLog(rawLogInput, webhookSecret, firstAccessToken);
            var noTokenInLog = !sanitizedLog.Contains(firstAccessToken, StringComparison.Ordinal)
                && !sanitizedLog.Contains(firstAccessToken[..12], StringComparison.Ordinal);
            var noSecretInLog = !sanitizedLog.Contains(webhookSecret, StringComparison.Ordinal);
            var noRawEmailInLog = !sanitizedLog.Contains(email, StringComparison.Ordinal);

            // 4. Fluxo completo de provisionamento nunca vaza o token gerado nos logs persistidos ou ILogger
            using var harness = new CheckoutTestHarness();
            harness.SendSignedWebhookAsync(new
            {
                order_id = $"ord-pii-{seed.Get}",
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email, full_name = fullName },
                Product = new { product_id = "kiwify-plan-standard" }
            }).GetAwaiter().GetResult();
            harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true).GetAwaiter().GetResult();

            var generatedToken = harness.Scheduler.EnqueuedEmails.Single().FirstAccessToken!;
            var allAppLogs = string.Join("\n",
                harness.ProcessJobLogger.Messages
                    .Concat(harness.EmailJobLogger.Messages)
                    .Concat(harness.ProvisioningLogger.Messages)
                    .Concat(harness.WebhookLogger.Messages)
                    .Concat(harness.Db.Logs.AsNoTracking().Select(l => l.Message + " " + l.Details)));

            var tokenNeverLogged = !allAppLogs.Contains(generatedToken, StringComparison.Ordinal)
                && !allAppLogs.Contains(Uri.EscapeDataString(generatedToken), StringComparison.Ordinal)
                && !allAppLogs.Contains(CheckoutTestHarness.DefaultSecret, StringComparison.Ordinal);

            return (emailMatchesPattern && emailHidesLocal && nameMatches && noTokenInLog && noSecretInLog && noRawEmailInLog && tokenNeverLogged)
                .ToProperty()
                .Label($"maskedEmail={maskedEmail}, maskedName={maskedName}, noToken={noTokenInLog}, tokenNeverLogged={tokenNeverLogged}");
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 21: Acesso admin-only ao painel
        // Validates: Requirements 8.2, 8.4
        [Fact]
        public async Task Non_admin_roles_receive_403_with_zero_data_and_admin_receives_200_on_all_audit_endpoints()
        {
            using var harness = new CheckoutTestHarness();
            await harness.SendSignedWebhookAsync(new
            {
                order_id = "ord-rbac-001",
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email = "rbac@exemplo.com", full_name = "Lucas Pereira" },
                Product = new { product_id = "kiwify-plan-standard" }
            });
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true);

            var auditId = (await harness.Db.CheckoutAuditEvents.AsNoTracking().SingleAsync()).Id;

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(harness.Db);
            builder.Services.AddSingleton<ICheckoutAuditTrailService>(harness.AuditTrail);
            builder.Services.AddSingleton<ICheckoutJobScheduler>(harness.Scheduler);
            builder.Services.AddAuthentication(TestRoleAuthHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestRoleAuthHandler>(TestRoleAuthHandler.SchemeName, _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddControllers()
                .AddApplicationPart(typeof(CheckoutAuditController).Assembly);

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllers();
            await app.StartAsync();

            try
            {
                var baseUri = new Uri(app.Urls.First());
                using var client = new HttpClient { BaseAddress = baseUri };

                var nonAdminRoles = new[]
                {
                    "AutonomousProfessional", "ClinicAdmin", "SchoolAdmin", "Teacher",
                    "Psychologist", "Psychopedagogue", "Coordinator", "Principal", "Secretary"
                };

                var routes = new[]
                {
                    "/api/v1/admin/checkout/events",
                    $"/api/v1/admin/checkout/events/{auditId}/payload",
                    "/api/v1/admin/checkout/events/ord-rbac-001/chain"
                };

                // 100+ verificações cobrindo todos os perfis não-admin e todas as rotas do painel
                for (var i = 0; i < 100; i++)
                {
                    var role = nonAdminRoles[i % nonAdminRoles.Length];
                    var route = routes[i % routes.Length];

                    using var req = new HttpRequestMessage(HttpMethod.Get, route);
                    req.Headers.Add(TestRoleAuthHandler.RoleHeader, role);

                    var resp = await client.SendAsync(req);
                    var content = await resp.Content.ReadAsStringAsync();

                    Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                    Assert.DoesNotContain("ord-rbac-001", content);
                    Assert.DoesNotContain("rbac@exemplo.com", content);
                    Assert.DoesNotContain("Lucas", content);
                }

                // Admin consegue acessar todas as rotas com 200 OK
                foreach (var route in routes)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, route);
                    req.Headers.Add(TestRoleAuthHandler.RoleHeader, "Admin");
                    req.Headers.Add(TestRoleAuthHandler.UserIdHeader, Guid.NewGuid().ToString());

                    var resp = await client.SendAsync(req);
                    Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                }

                // Req 10.2: nenhuma rota PUT/PATCH/DELETE de edição ou remoção sobre registros de auditoria
                using var deleteReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/admin/checkout/events/{auditId}");
                deleteReq.Headers.Add(TestRoleAuthHandler.RoleHeader, "Admin");
                var deleteResp = await client.SendAsync(deleteReq);
                Assert.True(
                    deleteResp.StatusCode == HttpStatusCode.NotFound || deleteResp.StatusCode == HttpStatusCode.MethodNotAllowed,
                    $"Expected 404/405 for DELETE audit event, got {deleteResp.StatusCode}");
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }

        public sealed record AuditFilterCase(int Seed, bool FilterGateway, bool FilterOrderId, bool FilterStatus, bool UseEmptyMatch, int InvalidParamMode);

        public static class AuditFilterCaseArb
        {
            public static Arbitrary<AuditFilterCase> Arbitrary()
            {
                return (from seed in Gen.Choose(1, 50000)
                        from fg in Arb.Generate<bool>()
                        from fo in Arb.Generate<bool>()
                        from fs in Arb.Generate<bool>()
                        from empty in Arb.Generate<bool>()
                        from invalid in Gen.Elements(0, 0, 0, 1, 2, 3, 4) // 0=valid, 1=page<1, 2=pageSize>50, 3=from>to, 4=badStatus
                        select new AuditFilterCase(seed, fg, fo, fs, empty, invalid)).ToArbitrary();
            }
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 22: Filtros do painel corretos
        // Validates: Requirements 8.7, 8.8, 8.9
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(AuditFilterCaseArb) })]
        public Property Audit_panel_filters_sort_descending_validate_bad_params_and_return_empty_200(AuditFilterCase c)
        {
            using var harness = new CheckoutTestHarness();

            // Insere registro em ProcessedWebhookEvent para confirmar isolamento (Req 8.10)
            harness.Db.ProcessedWebhookEvents.Add(new ProcessedWebhookEvent
            {
                Provider = SignatureProvider.NeckSign,
                EnvelopeOrDocumentToken = "env-necksign-isolated",
                EventState = "envelope.signed",
                ProcessedAt = DateTime.UtcNow
            });
            harness.Db.SaveChanges();

            var baseTime = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            var seeded = new[]
            {
                ("Kiwify", $"ord-a-{c.Seed}", "order_approved", CheckoutAuditEvent.ResultAceito, baseTime.AddMinutes(1)),
                ("Kiwify", $"ord-b-{c.Seed}", "pix_created", CheckoutAuditEvent.ResultNaoMapeado, baseTime.AddMinutes(2)),
                ("Hotmart", $"ord-c-{c.Seed}", "order_approved", CheckoutAuditEvent.ResultDuplicado, baseTime.AddMinutes(3)),
                ("Kiwify", $"ord-d-{c.Seed}", "unauthorized", CheckoutAuditEvent.ResultRejeitado, baseTime.AddMinutes(4))
            };

            foreach (var item in seeded)
            {
                harness.AuditTrail.RecordReceptionAsync(
                    item.Item1, item.Item2, item.Item3, "127.0.0.1", item.Item4,
                    System.Text.Encoding.UTF8.GetBytes("{}"), receivedAtUtc: item.Item5)
                    .GetAwaiter().GetResult();
            }

            var controller = new CheckoutAuditController(harness.Db, harness.AuditTrail, harness.Scheduler);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                        new Claim(ClaimTypes.Role, "Admin")
                    }, "Test"))
                }
            };

            if (c.InvalidParamMode == 1)
            {
                var r = controller.ListEvents(page: 0).GetAwaiter().GetResult();
                return (r is BadRequestObjectResult b && JsonSerializer.Serialize(b.Value).Contains("page")).ToProperty();
            }
            if (c.InvalidParamMode == 2)
            {
                var r = controller.ListEvents(pageSize: 51).GetAwaiter().GetResult();
                return (r is BadRequestObjectResult b && JsonSerializer.Serialize(b.Value).Contains("pageSize")).ToProperty();
            }
            if (c.InvalidParamMode == 3)
            {
                var r = controller.ListEvents(fromUtc: baseTime.AddHours(2), toUtc: baseTime).GetAwaiter().GetResult();
                return (r is BadRequestObjectResult b && JsonSerializer.Serialize(b.Value).Contains("fromUtc")).ToProperty();
            }
            if (c.InvalidParamMode == 4)
            {
                var r = controller.ListEvents(status: "status_inexistente").GetAwaiter().GetResult();
                return (r is BadRequestObjectResult b && JsonSerializer.Serialize(b.Value).Contains("status")).ToProperty();
            }

            if (c.UseEmptyMatch)
            {
                var r = controller.ListEvents(externalOrderId: "ord-never-exists").GetAwaiter().GetResult();
                var ok = r is OkObjectResult { Value: ApiResponse<CheckoutAuditEventsPageDto> { Data: { Items.Count: 0, TotalCount: 0 } } };
                return ok.ToProperty().Label("Expected 200 with empty list for non-matching valid filter.");
            }

            string? gw = c.FilterGateway ? "Kiwify" : null;
            string? oid = c.FilterOrderId ? $"ord-a-{c.Seed}" : null;
            string? st = c.FilterStatus ? CheckoutAuditEvent.ResultAceito : null;

            var resp = controller.ListEvents(
                fromUtc: baseTime,
                toUtc: baseTime.AddMinutes(10),
                gateway: gw,
                externalOrderId: oid,
                status: st,
                page: 1,
                pageSize: 50).GetAwaiter().GetResult();

            if (resp is not OkObjectResult { Value: ApiResponse<CheckoutAuditEventsPageDto> { Data: { } pageDto } })
            {
                return false.ToProperty().Label("Expected 200 OK with CheckoutAuditEventsPageDto.");
            }

            var expected = seeded
                .Where(s => gw is null || s.Item1 == gw)
                .Where(s => oid is null || s.Item2 == oid)
                .Where(s => st is null || s.Item4 == st)
                .OrderByDescending(s => s.Item5)
                .Select(s => s.Item2)
                .ToList();

            var actual = pageDto.Items.Select(i => i.ExternalOrderId).ToList();
            var isolatedFromSignature = pageDto.Items.All(i => i.ExternalOrderId != "env-necksign-isolated");

            return (expected.SequenceEqual(actual) && isolatedFromSignature)
                .ToProperty()
                .Label($"expected=[{string.Join(",", expected)}], actual=[{string.Join(",", actual)}]");
        }

        [Fact]
        public async Task Admin_payload_decrypt_masks_pii_by_default_logs_access_and_reveals_with_audit_log()
        {
            using var harness = new CheckoutTestHarness();
            await harness.SendSignedWebhookAsync(new
            {
                order_id = "ord-decrypt-001",
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email = "maria.clara@escola.edu.br", full_name = "Maria Clara Nogueira" },
                Product = new { product_id = "kiwify-plan-standard" }
            });
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true);

            var auditId = (await harness.Db.CheckoutAuditEvents.AsNoTracking().SingleAsync()).Id;
            var adminId = Guid.NewGuid();
            var controller = new CheckoutAuditController(harness.Db, harness.AuditTrail, harness.Scheduler)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim(ClaimTypes.NameIdentifier, adminId.ToString()),
                            new Claim(ClaimTypes.Role, "Admin")
                        }, "Test"))
                    }
                }
            };

            // 1. Default (reveal=false): allowlist (Req 12.1–12.3) mantém apenas campos permitidos e omite Customer.*
            var maskedResp = await controller.GetEventPayload(auditId, reveal: false);
            var maskedOk = Assert.IsType<OkObjectResult>(maskedResp);
            var maskedDto = Assert.IsType<ApiResponse<CheckoutPayloadResponseDto>>(maskedOk.Value).Data!;
            Assert.False(maskedDto.PiiRevealed);
            Assert.Contains("ord-decrypt-001", maskedDto.Payload);
            Assert.DoesNotContain("maria.clara@escola.edu.br", maskedDto.Payload);
            Assert.DoesNotContain("Maria Clara Nogueira", maskedDto.Payload);

            // 2. reveal=true: exige motivo (10-500 chars), retorna plaintext + registra log de revelação
            var revealedResp = await controller.GetEventPayload(auditId, reveal: true, reason: "Investigação de chamado suporte #12345");
            var revealedOk = Assert.IsType<OkObjectResult>(revealedResp);
            var revealedDto = Assert.IsType<ApiResponse<CheckoutPayloadResponseDto>>(revealedOk.Value).Data!;
            Assert.True(revealedDto.PiiRevealed);
            Assert.Contains("maria.clara@escola.edu.br", revealedDto.Payload);
            Assert.Contains("Maria Clara Nogueira", revealedDto.Payload);

            var logs = await harness.Db.Logs.AsNoTracking().ToListAsync();
            Assert.Contains(logs, l => l.EntityType == CheckoutAuditTrailService.CategoryAuditPayloadRead && l.UserID == adminId);
            Assert.Contains(logs, l => l.EntityType == CheckoutAuditTrailService.CategoryAuditPiiReveal && l.UserID == adminId);

            // 3. Cadeia de correlação completa (Req 10.6) e cadeia parcial para pedido inexistente (Req 10.7)
            var fullChainResp = await controller.GetCorrelationChain("ord-decrypt-001");
            var fullChain = Assert.IsType<ApiResponse<CheckoutCorrelationChainDto>>(Assert.IsType<OkObjectResult>(fullChainResp).Value).Data!;
            Assert.True(fullChain.ReceivedEvent.Exists);
            Assert.True(fullChain.IdempotencyRecord.Exists);
            Assert.True(fullChain.ProvisioningJob.Exists);
            Assert.True(fullChain.ProvisionedAccount.Exists);
            Assert.True(fullChain.TransactionalEmail.Exists);
            Assert.True(fullChain.Timeline.SequenceEqual(fullChain.Timeline.OrderBy(t => t.TimestampUtc)));

            var missingChainResp = await controller.GetCorrelationChain("ord-does-not-exist");
            var missingChain = Assert.IsType<ApiResponse<CheckoutCorrelationChainDto>>(Assert.IsType<OkObjectResult>(missingChainResp).Value).Data!;
            Assert.False(missingChain.ReceivedEvent.Exists);
            Assert.False(missingChain.IdempotencyRecord.Exists);
            Assert.NotNull(missingChain.ReceivedEvent.MissingReason);
        }

        [Fact]
        public async Task Manual_reprocess_requeues_failed_event_and_respects_idempotency_if_already_processed()
        {
            using var harness = new CheckoutTestHarness();
            await harness.SendSignedWebhookAsync(new
            {
                order_id = "ord-reproc-001",
                webhook_event_type = "order_approved",
                order_status = "paid",
                Customer = new { email = "reproc@exemplo.com", full_name = "Carlos Reproc" },
                Product = new { product_id = "kiwify-unmapped-first" }
            });
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: false);

            var auditId = (await harness.Db.CheckoutAuditEvents.AsNoTracking().SingleAsync()).Id;
            Assert.Equal(0, await harness.Db.Users.CountAsync());

            // Admin cadastra mapeamento do produto e dispara reprocessamento manual
            harness.Db.CheckoutProductPlanMaps.Add(new CheckoutProductPlanMap
            {
                Id = Guid.NewGuid(),
                Gateway = "Kiwify",
                ProductId = "kiwify-unmapped-first",
                PlanType = Domain.Plans.Enums.PlanType.Standard,
                QuotaDocuments = 5,
                DefaultMaxUsers = 0,
                Role = "AutonomousProfessional",
                PeriodMonths = 1
            });
            await harness.Db.SaveChangesAsync();

            var controller = new CheckoutAuditController(harness.Db, harness.AuditTrail, harness.Scheduler)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                            new Claim(ClaimTypes.Role, "Admin")
                        }, "Test"))
                    }
                }
            };

            var reprocResp = await controller.ReprocessEvent(auditId);
            Assert.IsType<OkObjectResult>(reprocResp);
            await harness.DrainEnqueuedJobsAsync(alsoDrainEmails: true);

            Assert.Equal(1, await harness.Db.Users.CountAsync());
            Assert.Equal(1, await harness.Db.ProcessedCheckoutEvents.CountAsync());

            // Segundo reprocessamento manual após já processado não enfileira nem duplica
            var beforeCount = harness.Scheduler.EnqueuedEvents.Count;
            var secondReproc = await controller.ReprocessEvent(auditId);
            Assert.IsType<OkObjectResult>(secondReproc);
            Assert.Equal(beforeCount, harness.Scheduler.EnqueuedEvents.Count);
        }
    }
}
