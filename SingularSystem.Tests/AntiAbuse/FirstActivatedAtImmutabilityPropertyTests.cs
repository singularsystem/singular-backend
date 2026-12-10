using System;
using System.Linq;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Services.TrialQuota;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class FirstActivatedAtImmutabilityPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 5: Data_Primeira_Ativação é imutável e os contadores e reservas não são afetados por upgrade, reativação ou renovação
        // Validates: Requirements 1.13, 1.14, 1.20
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(Flow2SequenceArb) })]
        public Property FirstActivatedAt_and_quota_state_survive_upgrades_reactivations_and_renewals_and_reject_direct_mutation(
            Flow2Op[] ops)
        {
            var id = Interlocked.Increment(ref _seq);
            var email = $"immut-{id}@singular.test";

            // Fluxo 1: compra nova Standard -> grava FirstActivatedAt
            var initialEvent = new CheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = $"ord-init-{id}",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = email,
                BuyerName = "Cliente Imutabilidade",
                ProductId = "kiwify-plan-standard",
                ReceivedAtUtc = DateTime.UtcNow
            };

            var flow1Result = _harness.ProvisioningService
                .ProvisionApprovedOrderInTransactionAsync(initialEvent)
                .GetAwaiter().GetResult();
            _harness.Db.SaveChanges();

            var sub = _harness.Db.PlanSubscriptions.AsNoTracking().Single(s => s.TenantId == flow1Result.TenantId);
            if (!sub.FirstActivatedAt.HasValue)
            {
                return false.ToProperty().Label("Fluxo 1 não gravou FirstActivatedAt.");
            }
            var originalFirstActivatedAt = sub.FirstActivatedAt.Value;

            // Consome 1 PDF confirmado e 1 reserva ativa antes da sequência de eventos do Fluxo 2
            var clock = new MutableTimeProvider(new DateTimeOffset(originalFirstActivatedAt.AddHours(2), TimeSpan.Zero));
            var windowSvc = new TrialWindowService(_harness.Db);
            var quotaSvc = new TrialQuotaService(
                _harness.Db,
                windowSvc,
                new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions()),
                timeProvider: clock);

            var confirmedKey = CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid());
            var r1 = quotaSvc.ReserveAsync(flow1Result.TenantId, TrialOperationType.Pdf, confirmedKey).GetAwaiter().GetResult();
            quotaSvc.ConfirmAsync(r1.ReservationId!.Value).GetAwaiter().GetResult();

            var activeKey = CountingKeyBuilder.NormalizeDocumentKey(Guid.NewGuid());
            var r2 = quotaSvc.ReserveAsync(flow1Result.TenantId, TrialOperationType.Pdf, activeKey).GetAwaiter().GetResult();

            // Aplica sequência arbitrária de upgrade, suspensão+reativação e renovação
            var opIndex = 0;
            foreach (var op in ops)
            {
                opIndex++;
                if (op == Flow2Op.UpgradeToGolden)
                {
                    var upg = new CheckoutEvent
                    {
                        Gateway = "Kiwify",
                        ExternalOrderId = $"ord-upg-{id}-{opIndex}",
                        EventType = CheckoutEventType.OrderApproved,
                        BuyerEmail = email,
                        BuyerName = "Cliente Imutabilidade",
                        ProductId = "kiwify-plan-golden",
                        ReceivedAtUtc = DateTime.UtcNow
                    };
                    _harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(upg).GetAwaiter().GetResult();
                    _harness.Db.SaveChanges();
                }
                else if (op == Flow2Op.Renew)
                {
                    var renew = new CheckoutEvent
                    {
                        Gateway = "Kiwify",
                        ExternalOrderId = $"ord-ren-{id}-{opIndex}",
                        EventType = CheckoutEventType.SubscriptionRenewed,
                        BuyerEmail = email,
                        ProductId = "kiwify-plan-golden",
                        ReceivedAtUtc = DateTime.UtcNow
                    };
                    _harness.TransitionService.RenewSubscriptionInTransactionAsync(renew).GetAwaiter().GetResult();
                    _harness.Db.SaveChanges();
                }
                else if (op == Flow2Op.SuspendAndReactivate)
                {
                    var cancel = new CheckoutEvent
                    {
                        Gateway = "Kiwify",
                        ExternalOrderId = $"ord-can-{id}-{opIndex}",
                        EventType = CheckoutEventType.SubscriptionCanceled,
                        BuyerEmail = email,
                        ProductId = "kiwify-plan-standard",
                        ReceivedAtUtc = DateTime.UtcNow
                    };
                    _harness.TransitionService.SuspendSubscriptionInTransactionAsync(cancel).GetAwaiter().GetResult();
                    _harness.Db.SaveChanges();

                    var react = new CheckoutEvent
                    {
                        Gateway = "Kiwify",
                        ExternalOrderId = $"ord-rea-{id}-{opIndex}",
                        EventType = CheckoutEventType.OrderApproved,
                        BuyerEmail = email,
                        ProductId = "kiwify-plan-standard",
                        ReceivedAtUtc = DateTime.UtcNow
                    };
                    _harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(react).GetAwaiter().GetResult();
                    _harness.Db.SaveChanges();
                }
            }

            // Verifica FirstActivatedAt, contador, chave confirmada e reserva ativa inalterados
            var subAfter = _harness.Db.PlanSubscriptions.AsNoTracking().Single(s => s.TenantId == flow1Result.TenantId);
            var counterAfter = _harness.Db.TrialQuotaCounters.AsNoTracking()
                .Single(c => c.TenantId == flow1Result.TenantId && c.OperationType == TrialOperationType.Pdf);
            var keysAfter = _harness.Db.TrialQuotaCountedKeys.AsNoTracking()
                .Count(k => k.TenantId == flow1Result.TenantId);
            var activeResAfter = _harness.Db.TrialQuotaReservations.AsNoTracking()
                .Single(r => r.Id == r2.ReservationId!.Value);

            // Verifica guarda de imutabilidade no DbContext (Req 1.14)
            var trackedSub = _harness.Db.PlanSubscriptions.Single(s => s.TenantId == flow1Result.TenantId);
            trackedSub.FirstActivatedAt = originalFirstActivatedAt.AddDays(10);
            var mutationRejected = false;
            try
            {
                _harness.Db.SaveChanges();
            }
            catch (InvalidOperationException)
            {
                mutationRejected = true;
                _harness.Db.Entry(trackedSub).Reload();
            }

            var ok = subAfter.FirstActivatedAt == originalFirstActivatedAt
                && counterAfter.Count == 1
                && keysAfter == 1
                && activeResAfter.State == TrialReservationState.Reserved
                && mutationRejected;

            return ok.ToProperty()
                .Label($"firstOk={subAfter.FirstActivatedAt == originalFirstActivatedAt}, count={counterAfter.Count}, keys={keysAfter}, mutationRejected={mutationRejected}");
        }

        public enum Flow2Op
        {
            UpgradeToGolden,
            Renew,
            SuspendAndReactivate
        }

        public static class Flow2SequenceArb
        {
            public static Arbitrary<Flow2Op[]> Arbitrary()
            {
                var gen = from len in Gen.Choose(1, 3)
                          from ops in Gen.ArrayOf(len, Gen.Elements(Flow2Op.UpgradeToGolden, Flow2Op.Renew, Flow2Op.SuspendAndReactivate))
                          select ops;
                return gen.ToArbitrary();
            }
        }
    }
}
