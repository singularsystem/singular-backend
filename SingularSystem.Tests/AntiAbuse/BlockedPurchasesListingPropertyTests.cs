using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Mvc;
using SingularSystem.Configuration;
using SingularSystem.Controllers.Integrations;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class BlockedPurchasesListingPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 25: Listagem de compras bloqueadas filtra expiradas e trunca o Hash_CPF
        // Validates: Requirements 8.4
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(BlockedListScenarioArb) })]
        public Property ListBlockedPurchases_filters_expired_and_status_and_truncates_hash_cpf(BlockedListScenario scenario)
        {
            using var harness = new CheckoutTestHarness();
            var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
            var monitor = new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions());

            var seeded = new List<(BlockedPurchase Entity, string FullHash)>();
            for (var i = 0; i < scenario.Items.Length; i++)
            {
                var spec = scenario.Items[i];
                var fullHash = $"{(i + 500):x64}"[..64];
                var blockedAt = spec.IsExpired
                    ? now.AddMonths(-12).AddSeconds(-i)
                    : now.AddDays(-spec.DaysAgoActive);

                var entity = new BlockedPurchase
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = $"blk-p25-{i}",
                    HashCpf = fullHash,
                    MatchedRefundRecordId = Guid.NewGuid(),
                    BlockedAtUtc = blockedAt,
                    RefundedAtUtc = spec.State == BlockedState.Devolvida ? blockedAt.AddMinutes(5) : null,
                    ProvisionedAtUtc = spec.State == BlockedState.Provisionada ? blockedAt.AddMinutes(5) : null,
                    ReleasedOrRefundedBy = spec.State == BlockedState.Devolvida ? "sistema/webhook" : null,
                    UpdatedAtUtc = blockedAt
                };
                harness.Db.BlockedPurchases.Add(entity);
                seeded.Add((entity, fullHash));
            }
            harness.Db.SaveChanges();

            var controller = new CheckoutAuditController(
                harness.Db,
                harness.AuditTrail,
                harness.Scheduler,
                optionsMonitor: monitor,
                timeProvider: clock);

            var actionResult = controller.ListBlockedPurchases(
                status: scenario.StatusFilter,
                page: 1,
                pageSize: 50).GetAwaiter().GetResult();

            var okResult = actionResult as OkObjectResult;
            var apiResp = okResult?.Value as ApiResponse<BlockedPurchasesPageDto>;
            if (apiResp?.Data is null)
            {
                return false.ToProperty().Label("Esperado 200 Ok com BlockedPurchasesPageDto.");
            }

            var data = apiResp.Data;
            var serialized = JsonSerializer.Serialize(apiResp);

            var expected = seeded
                .Where(x => !RetentionPolicy.IsExpired(x.Entity.BlockedAtUtc, now, 12))
                .Where(x => scenario.StatusFilter switch
                {
                    "pendente" => !x.Entity.RefundedAtUtc.HasValue && !x.Entity.ProvisionedAtUtc.HasValue,
                    "devolvida" => x.Entity.RefundedAtUtc.HasValue,
                    "provisionada" => x.Entity.ProvisionedAtUtc.HasValue,
                    "concluida" => x.Entity.RefundedAtUtc.HasValue || x.Entity.ProvisionedAtUtc.HasValue,
                    _ => true
                })
                .ToList();

            var countOk = data.TotalCount == expected.Count && data.Items.Count == expected.Count;
            var noFullHashLeaked = seeded.All(s => !serialized.Contains(s.FullHash, StringComparison.OrdinalIgnoreCase));
            var prefixesOk = data.Items.All(it =>
            {
                var src = seeded.Single(s => s.Entity.Id == it.Id);
                return it.HashCpfPrefix.Length <= 8 && it.HashCpfPrefix == src.FullHash[..8];
            });

            return (countOk && noFullHashLeaked && prefixesOk)
                .ToProperty()
                .Label($"count={countOk} ({data.Items.Count}/{expected.Count}), noLeak={noFullHashLeaked}, prefixesOk={prefixesOk}");
        }

        public enum BlockedState { Pendente, Devolvida, Provisionada }
        public sealed record BlockedSeedSpec(bool IsExpired, int DaysAgoActive, BlockedState State);
        public sealed record BlockedListScenario(BlockedSeedSpec[] Items, string? StatusFilter);

        public static class BlockedListScenarioArb
        {
            public static Arbitrary<BlockedListScenario> Arbitrary()
            {
                var specGen = from exp in Arb.Generate<bool>()
                              from days in Gen.Choose(0, 360)
                              from state in Gen.Elements(BlockedState.Pendente, BlockedState.Devolvida, BlockedState.Provisionada)
                              select new BlockedSeedSpec(exp, days, state);

                var gen = from count in Gen.Choose(0, 10)
                          from items in Gen.ArrayOf(count, specGen)
                          from statusFilter in Gen.Elements<string?>(null, "pendente", "devolvida", "provisionada", "concluida")
                          select new BlockedListScenario(items, statusFilter);

                return gen.ToArbitrary();
            }
        }
    }
}
