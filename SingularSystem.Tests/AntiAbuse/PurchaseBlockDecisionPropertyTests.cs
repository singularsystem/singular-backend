using System;
using System.Collections.Generic;
using System.Linq;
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
    public sealed class PurchaseBlockDecisionPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 23: Decisão de Bloqueio_Recompra
        // Validates: Requirements 1.9, 4.10, 8.1, 8.2, 8.3, 8.6, 8.7, 8.10, 8.11, 8.12, 8.15, 8.16
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(BlockScenarioArb) })]
        public Property Purchase_block_decision_matches_window_grant_and_chargeback_rules_idempotently(BlockScenario scenario)
        {
            var id = Interlocked.Increment(ref _seq);
            var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));

            var options = new CheckoutOptions
            {
                HashCpfSecret = scenario.SecretConfigured ? "segredo-antiabuso-p23-fixo" : string.Empty,
                Chargeback = new CheckoutChargebackOptions { CountsForBlock = scenario.CountsForBlock },
                Retention = new CheckoutRetentionOptions { MonthsToExpire = 12 },
                SupportEmail = "suporte@singularsystem.com.br"
            };

            var monitor = new MutableOptionsMonitor<CheckoutOptions>(options);
            var hashService = new HashCpfService(monitor);
            var scheduler = new RecordingCheckoutJobScheduler();
            var blockService = new PurchaseBlockService(
                _harness.Db,
                monitor,
                jobScheduler: scheduler,
                auditTrail: _harness.AuditTrail,
                timeProvider: clock);

            var cpfDigits = $"{(10000000000L + id):D11}";
            var rawCpf = scenario.CpfPresent ? cpfDigits : null;
            var computedHash = hashService.Compute(rawCpf, $"ord-p23-{id}").HashCpf;

            // Para popular o histórico, usamos o hash determinístico (mesmo quando secret está vazio, simulando histórico prévio)
            var historicalHash = new HashCpfService(new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions
            {
                HashCpfSecret = "segredo-antiabuso-p23-fixo"
            })).Compute(cpfDigits).HashCpf!;

            // Seed RefundRecords
            var seededRefunds = new List<RefundRecord>();
            for (var i = 0; i < scenario.Refunds.Length; i++)
            {
                var r = scenario.Refunds[i];
                var occurredAt = now.AddDays(-r.DaysAgo);
                var rec = new RefundRecord
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = $"ref-p23-{id}-{i}",
                    TenantId = $"t-p23-{id}-{i}",
                    HashCpf = historicalHash,
                    Origin = r.Origin,
                    OccurredAtUtc = occurredAt
                };
                _harness.Db.RefundRecords.Add(rec);
                seededRefunds.Add(rec);
            }

            // Seed BlockReleaseGrants
            var seededGrants = new List<BlockReleaseGrant>();
            for (var i = 0; i < scenario.Grants.Length; i++)
            {
                var g = scenario.Grants[i];
                var grant = new BlockReleaseGrant
                {
                    Id = Guid.NewGuid(),
                    HashCpf = historicalHash,
                    ExternalOrderId = $"prev-blk-p23-{id}-{i}",
                    AdminUserId = "admin-1",
                    Reason = "Liberação válida",
                    GrantedAtUtc = now.AddDays(-g.DaysAgo)
                };
                _harness.Db.BlockReleaseGrants.Add(grant);
                seededGrants.Add(grant);
            }
            _harness.Db.SaveChanges();

            // Calcula o resultado esperado pela especificação (Property 23)
            var latestValidGrant = seededGrants
                .Where(g => !RetentionPolicy.IsExpired(g.GrantedAtUtc, now, 12))
                .OrderByDescending(g => g.GrantedAtUtc)
                .FirstOrDefault();

            var expectedBlocked = scenario.SecretConfigured
                && scenario.CpfPresent
                && seededRefunds.Any(r =>
                    (scenario.CountsForBlock || r.Origin != RefundOrigin.Chargeback)
                    && r.OccurredAtUtc <= now
                    && !RetentionPolicy.IsExpired(r.OccurredAtUtc, now, 12)
                    && (latestValidGrant is null || r.OccurredAtUtc > latestValidGrant.GrantedAtUtc));

            var orderId = $"ord-new-p23-{id}";
            var ev = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = orderId,
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = $"buyer-p23-{id}@escola.edu.br",
                BuyerCpfRaw = rawCpf,
                ProductId = "kiwify-plan-standard",
                ReceivedAtUtc = now
            };

            var decision1 = blockService.EvaluateAsync(ev, computedHash, Guid.NewGuid()).GetAwaiter().GetResult();
            blockService.EnqueueSupportAlertPostCommitAsync(ev, decision1, Guid.NewGuid()).GetAwaiter().GetResult();

            // Reavaliação idempotente do mesmo evento (Req 8.12)
            var decision2 = blockService.EvaluateAsync(ev, computedHash, Guid.NewGuid()).GetAwaiter().GetResult();
            blockService.EnqueueSupportAlertPostCommitAsync(ev, decision2, Guid.NewGuid()).GetAwaiter().GetResult();

            var blockedRows = _harness.Db.BlockedPurchases.AsNoTracking()
                .Where(b => b.ExternalOrderId == orderId)
                .ToList();

            var expectedBlockedRows = expectedBlocked ? 1 : 0;
            var expectedAlerts = expectedBlocked ? 1 : 0;

            var ok = decision1.IsBlocked == expectedBlocked
                && decision2.IsBlocked == expectedBlocked
                && blockedRows.Count == expectedBlockedRows
                && scheduler.EnqueuedEmails.Count == expectedAlerts
                && (!expectedBlocked || (blockedRows[0].HashCpf == computedHash && decision1.MatchedRefundRecordId.HasValue));

            return ok.ToProperty().Label(
                $"expected={expectedBlocked}, d1={decision1.IsBlocked}, d2={decision2.IsBlocked}, rows={blockedRows.Count}, alerts={scheduler.EnqueuedEmails.Count}");
        }

        public sealed record RefundInput(int DaysAgo, RefundOrigin Origin);
        public sealed record GrantInput(int DaysAgo);
        public sealed record BlockScenario(bool SecretConfigured, bool CpfPresent, bool CountsForBlock, RefundInput[] Refunds, GrantInput[] Grants);

        public static class BlockScenarioArb
        {
            public static Arbitrary<BlockScenario> Arbitrary()
            {
                var refundGen = from days in Gen.Elements(0, 1, 5, 30, 180, 364, 365, 366, 420)
                                from origin in Gen.Elements(RefundOrigin.Reembolso, RefundOrigin.Chargeback)
                                select new RefundInput(days, origin);

                var grantGen = from days in Gen.Elements(0, 2, 20, 200, 365, 400)
                               select new GrantInput(days);

                var gen = from secret in Gen.Elements(true, true, true, false)
                          from cpf in Gen.Elements(true, true, true, false)
                          from countsCb in Arb.Generate<bool>()
                          from rCount in Gen.Choose(0, 3)
                          from refunds in Gen.ArrayOf(rCount, refundGen)
                          from gCount in Gen.Choose(0, 2)
                          from grants in Gen.ArrayOf(gCount, grantGen)
                          select new BlockScenario(secret, cpf, countsCb, refunds, grants);

                return gen.ToArbitrary();
            }
        }
    }
}
