using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class BlockReleaseCreationPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 26: Criação de Liberação_Bloqueio copia o Hash_CPF da compra e é idempotente para repetições válidas
        // Validates: Requirements 9.4, 9.7, 9.13
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ReleaseCreationCaseArb) })]
        public Property Block_release_copies_hash_is_idempotent_until_posterior_refund_and_audits_action(ReleaseCreationCase testCase)
        {
            var id = Interlocked.Increment(ref _seq);
            var now = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
            var options = new CheckoutOptions
            {
                Kiwify = _harness.Options.Kiwify,
                HashCpfSecret = "segredo-p26-teste",
                Retention = new CheckoutRetentionOptions { MonthsToExpire = 12 }
            };
            var monitor = new MutableOptionsMonitor<CheckoutOptions>(options);
            var hashService = new HashCpfService(monitor);
            var cpf = $"{(30000000000L + id):D11}";
            var hashCpf = hashService.Compute(cpf).HashCpf!;
            var orderId = $"ord-p26-{id}";
            var adminId = $"admin-p26-{id}";

            // Reembolso prévio
            var priorRefund = new RefundRecord
            {
                Id = Guid.NewGuid(),
                ExternalOrderId = $"ref-prior-p26-{id}",
                TenantId = $"t-p26-{id}",
                HashCpf = hashCpf,
                Origin = RefundOrigin.Reembolso,
                OccurredAtUtc = now.AddDays(-5)
            };
            _harness.Db.RefundRecords.Add(priorRefund);

            var raw = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                order_id = orderId,
                webhook_event_type = "order_approved",
                Customer = new { email = $"p26-{id}@escola.edu.br", full_name = "Cliente P26", CPF = cpf },
                Product = new { product_id = "kiwify-plan-standard", product_name = "Standard" }
            }));
            var audit = _harness.AuditTrail.RecordReceptionAsync(
                "Kiwify", orderId, "order_approved", "198.51.100.1",
                CheckoutAuditEvent.ResultAceito, raw, receivedAtUtc: now.AddMinutes(-10)).GetAwaiter().GetResult();

            _harness.Db.BlockedPurchases.Add(new BlockedPurchase
            {
                Id = Guid.NewGuid(),
                ExternalOrderId = orderId,
                HashCpf = hashCpf,
                MatchedRefundRecordId = priorRefund.Id,
                BlockedAtUtc = now.AddMinutes(-10),
                CheckoutAuditEventId = audit.Id,
                UpdatedAtUtc = now.AddMinutes(-10)
            });
            _harness.Db.SaveChanges();

            var reprocessor = new BlockedPurchaseReprocessor(
                _harness.Db, _harness.AuditTrail, _harness.AdapterSelector, _harness.ProvisioningService, timeProvider: clock);
            var service = new BlockReleaseService(
                _harness.Db, reprocessor, monitor, _harness.Scheduler, _harness.AuditTrail, timeProvider: clock);

            // 1. Primeira solicitação -> 201 Created, copia exatamente HashCpf da compra, audita Admin + motivo, devolve apenas prefixo (8 chars)
            var r1 = service.CreateAsync(orderId, testCase.Reason, adminId).GetAwaiter().GetResult();
            var grantsAfter1 = _harness.Db.BlockReleaseGrants.AsNoTracking()
                .Where(g => g.HashCpf == hashCpf)
                .OrderBy(g => g.GrantedAtUtc)
                .ToList();

            var auditExists = _harness.Db.Logs.AsNoTracking()
                .Any(l => l.EntityType == BlockReleaseService.CategoryBlockReleaseGrant
                       && l.EntityID == r1.GrantId
                       && l.Details != null
                       && l.Details.Contains(adminId)
                       && !l.Details.Contains(hashCpf)
                       && !l.Details.Contains(cpf));

            // 2. Repetição sem novo reembolso posterior -> 200 OK, reaproveita mesma grant sem criar segunda
            clock.Advance(TimeSpan.FromHours(1));
            var r2 = service.CreateAsync(orderId, testCase.Reason, adminId).GetAwaiter().GetResult();
            var grantsAfter2 = _harness.Db.BlockReleaseGrants.AsNoTracking()
                .Where(g => g.HashCpf == hashCpf)
                .ToList();

            if (r1.Status != BlockReleaseStatus.Created
                || grantsAfter1.Count != 1
                || grantsAfter1[0].HashCpf != hashCpf
                || r1.HashCpfPrefix != hashCpf[..8]
                || !auditExists
                || r2.Status != BlockReleaseStatus.ReusedOrAlreadyProvisioned
                || r2.GrantId != r1.GrantId
                || grantsAfter2.Count != 1)
            {
                return false.ToProperty().Label(
                    $"First/Repeat failed: r1={r1.Status}, r2={r2.Status}, g1={grantsAfter1.Count}, g2={grantsAfter2.Count}, audit={auditExists}");
            }

            // 3. Se houver um RefundRecord posterior à GrantedAtUtc na janela, nova solicitação cria nova grant e preserva a anterior!
            if (testCase.AddPosteriorRefund)
            {
                clock.Advance(TimeSpan.FromHours(2));
                var posteriorTime = clock.GetUtcNow().UtcDateTime;
                _harness.Db.RefundRecords.Add(new RefundRecord
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = $"ref-post-p26-{id}",
                    TenantId = $"t-post-p26-{id}",
                    HashCpf = hashCpf,
                    Origin = RefundOrigin.Reembolso,
                    OccurredAtUtc = posteriorTime
                });
                _harness.Db.SaveChanges();

                clock.Advance(TimeSpan.FromMinutes(10));
                var r3 = service.CreateAsync(orderId, "Nova liberação após reembolso posterior", adminId).GetAwaiter().GetResult();
                var grantsAfter3 = _harness.Db.BlockReleaseGrants.AsNoTracking()
                    .Where(g => g.HashCpf == hashCpf)
                    .OrderBy(g => g.GrantedAtUtc)
                    .ToList();

                return (grantsAfter3.Count == 2
                    && r3.GrantId != r1.GrantId
                    && grantsAfter3[0].Id == r1.GrantId
                    && grantsAfter3[1].Id == r3.GrantId)
                    .ToProperty()
                    .Label($"PosteriorRefund: count={grantsAfter3.Count}, r3Grant={r3.GrantId}, r1Grant={r1.GrantId}");
            }

            return true.ToProperty();
        }

        public sealed record ReleaseCreationCase(string Reason, bool AddPosteriorRefund);

        public static class ReleaseCreationCaseArb
        {
            public static Arbitrary<ReleaseCreationCase> Arbitrary()
            {
                var reasons = new[]
                {
                    "Compra legítima validada com o cliente.",
                    "Erro operacional no primeiro pagamento; cliente autorizou nova cobrança.",
                    "A",
                    new string('R', 500)
                };

                var gen = from reason in Gen.Elements(reasons)
                          from addPosterior in Arb.Generate<bool>()
                          select new ReleaseCreationCase(reason, addPosterior);
                return gen.ToArbitrary();
            }
        }
    }
}
