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
    public sealed class BlockReleasesListingPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 27: Listagem de liberações filtra expiradas e nunca expõe o hash completo
        // Validates: Requirements 9.11
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ReleaseListScenarioArb) })]
        public Property ListBlockReleases_excludes_expired_and_never_exposes_full_hash(ReleaseListScenario scenario)
        {
            using var harness = new CheckoutTestHarness();
            var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
            var monitor = new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions());

            var seeded = new List<(BlockReleaseGrant Grant, string FullHash)>();
            for (var i = 0; i < scenario.Items.Length; i++)
            {
                var spec = scenario.Items[i];
                var fullHash = $"{(i + 700):x64}"[..64];
                var grantedAt = spec.IsExpired
                    ? now.AddMonths(-12).AddSeconds(-i)
                    : now.AddDays(-spec.DaysAgoActive);

                var grant = new BlockReleaseGrant
                {
                    Id = Guid.NewGuid(),
                    HashCpf = fullHash,
                    ExternalOrderId = $"gr-p27-{i}",
                    AdminUserId = "admin-1",
                    Reason = $"Motivo {i}",
                    GrantedAtUtc = grantedAt
                };
                harness.Db.BlockReleaseGrants.Add(grant);
                seeded.Add((grant, fullHash));
            }
            harness.Db.SaveChanges();

            var controller = new CheckoutAuditController(
                harness.Db,
                harness.AuditTrail,
                harness.Scheduler,
                optionsMonitor: monitor,
                timeProvider: clock);

            var actionResult = controller.ListBlockReleases(page: 1, pageSize: 50).GetAwaiter().GetResult();
            var okResult = actionResult as OkObjectResult;
            var apiResp = okResult?.Value as ApiResponse<BlockReleaseGrantsPageDto>;
            if (apiResp?.Data is null)
            {
                return false.ToProperty().Label("Esperado 200 Ok com BlockReleaseGrantsPageDto.");
            }

            var data = apiResp.Data;
            var serialized = JsonSerializer.Serialize(apiResp);

            var expected = seeded
                .Where(x => !RetentionPolicy.IsExpired(x.Grant.GrantedAtUtc, now, 12))
                .ToList();

            var countOk = data.TotalCount == expected.Count && data.Items.Count == expected.Count;
            var noFullHashLeaked = seeded.All(s => !serialized.Contains(s.FullHash, StringComparison.OrdinalIgnoreCase));
            var prefixesOk = data.Items.All(it =>
            {
                var src = seeded.Single(s => s.Grant.Id == it.Id);
                return it.HashCpfPrefix.Length <= 8 && it.HashCpfPrefix == src.FullHash[..8];
            });

            return (countOk && noFullHashLeaked && prefixesOk)
                .ToProperty()
                .Label($"count={countOk} ({data.Items.Count}/{expected.Count}), noLeak={noFullHashLeaked}, prefixesOk={prefixesOk}");
        }

        public sealed record ReleaseSeedSpec(bool IsExpired, int DaysAgoActive);
        public sealed record ReleaseListScenario(ReleaseSeedSpec[] Items);

        public static class ReleaseListScenarioArb
        {
            public static Arbitrary<ReleaseListScenario> Arbitrary()
            {
                var specGen = from exp in Arb.Generate<bool>()
                              from days in Gen.Choose(0, 360)
                              select new ReleaseSeedSpec(exp, days);

                var gen = from count in Gen.Choose(0, 10)
                          from items in Gen.ArrayOf(count, specGen)
                          select new ReleaseListScenario(items);

                return gen.ToArbitrary();
            }
        }
    }
}
