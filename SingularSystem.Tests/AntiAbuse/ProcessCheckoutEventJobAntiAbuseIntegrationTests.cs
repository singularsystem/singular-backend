using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class ProcessCheckoutEventJobAntiAbuseIntegrationTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness;
        private readonly MutableTimeProvider _clock;
        private readonly ProcessCheckoutEventJob _job;
        private readonly HashCpfService _hashService;

        public ProcessCheckoutEventJobAntiAbuseIntegrationTests()
        {
            var options = new CheckoutOptions
            {
                Kiwify = new KiwifyCheckoutOptions
                {
                    WebhookToken = CheckoutTestHarness.DefaultSecret,
                    SignatureParam = "signature",
                    HmacAlgorithm = "SHA1"
                },
                HashCpfSecret = "segredo-integracao-antiabuso-87",
                SupportEmail = "singularsystemm@gmail.com",
                Chargeback = new CheckoutChargebackOptions { CountsForBlock = true },
                Retry = new CheckoutRetryOptions { Attempts = 3, DelaySeconds = 60 },
                EmailRetry = new CheckoutEmailRetryOptions { MaxAttempts = 5, InitialDelaySeconds = 30, MaxDelaySeconds = 480 },
                SupportAlertRetry = new CheckoutSupportAlertRetryOptions { Attempts = 5 },
                TokenLifetimeHours = 24,
                FrontendUrl = "https://app.singularsystem.com.br"
            };

            _harness = new CheckoutTestHarness(customOptions: options);
            _clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
            var monitor = new MutableOptionsMonitor<CheckoutOptions>(options);

            _hashService = new HashCpfService(monitor);
            var blockService = new PurchaseBlockService(_harness.Db, monitor, _harness.Scheduler, _harness.AuditTrail, timeProvider: _clock);
            var releaseHandler = new BlockedPurchaseReleaseHandler(_harness.Db, _harness.AuditTrail, timeProvider: _clock);
            var refundService = new RefundRecordService(_harness.Db, monitor, _harness.AuditTrail);
            var alertService = new RefundSeriesAlertService(_harness.Db, monitor, _harness.AuditTrail);

            _job = new ProcessCheckoutEventJob(
                _harness.Db,
                _harness.AdapterSelector,
                _harness.AuditTrail,
                _harness.ProvisioningService,
                _harness.TransitionService,
                _harness.Scheduler,
                Microsoft.Extensions.Options.Options.Create(options),
                _harness.ProcessJobLogger,
                _hashService,
                blockService,
                releaseHandler,
                refundService,
                alertService);
        }

        public void Dispose() => _harness.Dispose();

        private async Task SendAndProcessAsync(object payload)
        {
            var before = _harness.Scheduler.EnqueuedEvents.Count;
            var res = await _harness.SendSignedWebhookAsync(payload);
            Assert.IsType<OkObjectResult>(res);

            for (var i = before; i < _harness.Scheduler.EnqueuedEvents.Count; i++)
            {
                var item = _harness.Scheduler.EnqueuedEvents[i];
                await _job.ExecuteAsync(item.AuditEventId, item.JobId, CancellationToken.None);
            }
        }

        [Fact]
        public async Task EndToEnd_purchase_refund_then_rebuy_with_same_cpf_blocks_and_alerts_support_once()
        {
            const string cpf = "123.456.789-01";

            // 1. Primeira compra -> provisiona normalmente
            await SendAndProcessAsync(new
            {
                order_id = "ord-int-1",
                webhook_event_type = "order_approved",
                Customer = new { email = "primeiro@escola.edu.br", full_name = "Primeiro Comprador", CPF = cpf },
                Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
            });

            Assert.Single(_harness.Db.Users.AsNoTracking().ToList());
            Assert.Single(_harness.Db.PlanSubscriptions.AsNoTracking().ToList());

            // 2. Reembolso -> grava RefundRecord + suspende assinatura
            await SendAndProcessAsync(new
            {
                order_id = "ord-int-1",
                webhook_event_type = "order_refunded",
                Customer = new { email = "primeiro@escola.edu.br", full_name = "Primeiro Comprador", CPF = cpf },
                Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
            });

            Assert.Single(_harness.Db.RefundRecords.AsNoTracking().ToList());
            Assert.Equal(SubscriptionStatus.Suspended, _harness.Db.PlanSubscriptions.AsNoTracking().Single().Status);

            // 3. Recompra com outro e-mail mas MESMO CPF -> BLOQUEADA!
            var emailCountBefore = _harness.Scheduler.EnqueuedEmails.Count;
            await SendAndProcessAsync(new
            {
                order_id = "ord-int-2",
                webhook_event_type = "order_approved",
                Customer = new { email = "segundo@outraescola.edu.br", full_name = "Outro Nome", CPF = cpf },
                Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
            });

            // Nenhum novo usuário/tenant criado
            Assert.Single(_harness.Db.Users.AsNoTracking().ToList());
            Assert.Single(_harness.Db.BlockedPurchases.AsNoTracking().ToList());
            var blocked = _harness.Db.BlockedPurchases.AsNoTracking().Single();
            Assert.Equal("ord-int-2", blocked.ExternalOrderId);
            Assert.Equal(_hashService.Compute(cpf).HashCpf, blocked.HashCpf);

            // E-mail de suporte enfileirado (NENHUM Welcome enfileirado!)
            var newEmails = _harness.Scheduler.EnqueuedEmails.Skip(emailCountBefore).ToList();
            Assert.Single(newEmails);
            Assert.Equal(CheckoutEmailType.BlockedPurchaseSupportAlert, newEmails[0].EmailType);
            Assert.Equal("singularsystemm@gmail.com", newEmails[0].RecipientEmail);

            // 4. Reentrega duplicada do MESMO evento bloqueado -> idempotente, sem duplicar BlockedPurchase nem alerta
            await SendAndProcessAsync(new
            {
                order_id = "ord-int-2",
                webhook_event_type = "order_approved",
                Customer = new { email = "segundo@outraescola.edu.br", full_name = "Outro Nome", CPF = cpf },
                Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
            });

            Assert.Single(_harness.Db.Users.AsNoTracking().ToList());
            Assert.Single(_harness.Db.BlockedPurchases.AsNoTracking().ToList());
            Assert.Single(_harness.Scheduler.EnqueuedEmails.Where(e => e.EmailType == CheckoutEmailType.BlockedPurchaseSupportAlert));
        }

        [Fact]
        public async Task Reverse_order_refund_before_blocked_approval_marks_blocked_refunded_and_skips_support_alert()
        {
            const string cpf = "987.654.321-00";
            var hashCpf = _hashService.Compute(cpf).HashCpf!;

            // Histórico prévio de reembolso para esse CPF
            _harness.Db.RefundRecords.Add(new RefundRecord
            {
                Id = Guid.NewGuid(),
                ExternalOrderId = "ord-old-rev",
                TenantId = "t-old-rev",
                HashCpf = hashCpf,
                Origin = RefundOrigin.Reembolso,
                OccurredAtUtc = _clock.GetUtcNow().UtcDateTime.AddDays(-5)
            });
            await _harness.Db.SaveChangesAsync();

            // 1. Chega order_refunded ANTES do order_approved -> diagnóstico órfão sem erro e sem novo RefundRecord
            await SendAndProcessAsync(new
            {
                order_id = "ord-rev-1",
                webhook_event_type = "order_refunded",
                Customer = new { email = "rev@escola.edu.br", full_name = "Cliente Rev", CPF = cpf },
                Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
            });

            Assert.Single(_harness.Db.RefundRecords.AsNoTracking().ToList()); // apenas o histórico prévio
            Assert.Contains(_harness.Db.Logs.AsNoTracking().ToList(),
                l => l.EntityType == BlockedPurchaseReleaseHandler.CategoryOrphanRefund
                  && l.Message.Contains(BlockedPurchaseReleaseHandler.OrphanMessagePrefix));

            // 2. Depois chega o order_approved -> bloqueia e já nasce marcada como devolvida, SEM enviar Aviso_Suporte!
            await SendAndProcessAsync(new
            {
                order_id = "ord-rev-1",
                webhook_event_type = "order_approved",
                Customer = new { email = "rev@escola.edu.br", full_name = "Cliente Rev", CPF = cpf },
                Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
            });

            var blocked = _harness.Db.BlockedPurchases.AsNoTracking().Single(b => b.ExternalOrderId == "ord-rev-1");
            Assert.NotNull(blocked.RefundedAtUtc);
            Assert.Equal(BlockedPurchaseReleaseHandler.SystemWebhookActor, blocked.ReleasedOrRefundedBy);
            Assert.Empty(_harness.Scheduler.EnqueuedEmails.Where(e => e.EmailType == CheckoutEmailType.BlockedPurchaseSupportAlert));
        }

        [Fact]
        public async Task Upgrade_or_reactivation_of_existing_tenant_is_never_evaluated_by_purchase_block()
        {
            const string cpf = "555.444.333-22";

            // 1. Cria conta existente
            await SendAndProcessAsync(new
            {
                order_id = "ord-upg-1",
                webhook_event_type = "order_approved",
                Customer = new { email = "upgrade@escola.edu.br", full_name = "Cliente Existente", CPF = cpf },
                Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
            });

            // 2. Reembolsa a conta -> grava RefundRecord com o mesmo CPF e suspende
            await SendAndProcessAsync(new
            {
                order_id = "ord-upg-1",
                webhook_event_type = "order_refunded",
                Customer = new { email = "upgrade@escola.edu.br", full_name = "Cliente Existente", CPF = cpf },
                Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
            });

            Assert.Equal(SubscriptionStatus.Suspended, _harness.Db.PlanSubscriptions.AsNoTracking().Single().Status);

            // 3. Reativação/upgrade com o MESMO e-mail -> Fluxo 2 -> NÃO é avaliada pelo bloqueio de recompra (Req 8.8)!
            await SendAndProcessAsync(new
            {
                order_id = "ord-upg-2",
                webhook_event_type = "order_approved",
                Customer = new { email = "upgrade@escola.edu.br", full_name = "Cliente Existente", CPF = cpf },
                Product = new { product_id = "kiwify-plan-golden", product_name = "Golden" }
            });

            Assert.Empty(_harness.Db.BlockedPurchases.AsNoTracking().ToList());
            var sub = _harness.Db.PlanSubscriptions.AsNoTracking().Single();
            Assert.Equal(SubscriptionStatus.Active, sub.Status);
            Assert.Equal(PlanType.Golden, sub.PlanType);
        }
    }
}
