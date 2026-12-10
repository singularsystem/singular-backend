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
    public sealed class RefundAlertsListingPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 22: Listagem de alertas filtra expirados, filtra por tipo, ordena e pagina corretamente
        // Validates: Requirements 6.3, 6.4, 6.5, 6.6, 6.10
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(AlertListScenarioArb) })]
        public Property ListRefundAlerts_filters_expired_and_type_sorts_desc_paginates_and_truncates_cpf_hash(AlertListScenario scenario)
        {
            using var harness = new CheckoutTestHarness();
            var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
            var monitor = new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions());

            var seeded = new List<RefundSeriesAlert>();
            for (var i = 0; i < scenario.Items.Length; i++)
            {
                var spec = scenario.Items[i];
                var fullHash = $"{(i + 100):x64}"[..64];
                var keyVal = spec.KeyType == RefundAlertKeyType.Cpf
                    ? fullHash
                    : $"escola-{i}.edu.br";

                var lastAt = spec.IsExpired
                    ? now.AddMonths(-12).AddSeconds(-i)
                    : now.AddDays(-spec.DaysAgoActive);

                var alert = new RefundSeriesAlert
                {
                    Id = Guid.NewGuid(),
                    KeyType = spec.KeyType,
                    KeyValue = keyVal,
                    RefundCount = 2 + (i % 4),
                    ExternalOrderIdsJson = JsonSerializer.Serialize(new[] { $"o-{i}-1", $"o-{i}-2" }),
                    FirstRefundAtUtc = lastAt.AddDays(-10),
                    LastRefundAtUtc = lastAt
                };
                harness.Db.RefundSeriesAlerts.Add(alert);
                seeded.Add(alert);
            }
            harness.Db.SaveChanges();

            var controller = new CheckoutAuditController(
                harness.Db,
                harness.AuditTrail,
                harness.Scheduler,
                optionsMonitor: monitor,
                timeProvider: clock);

            var actionResult = controller.ListRefundAlerts(
                type: scenario.TypeFilter,
                page: scenario.Page,
                pageSize: scenario.PageSize).GetAwaiter().GetResult();

            var okResult = actionResult as OkObjectResult;
            var apiResp = okResult?.Value as ApiResponse<RefundAlertsPageDto>;
            if (apiResp?.Data is null)
            {
                return false.ToProperty().Label("Esperado 200 Ok com RefundAlertsPageDto.");
            }

            var data = apiResp.Data;
            var serializedJson = JsonSerializer.Serialize(apiResp);

            // Calcula expectativa exata
            RefundAlertKeyType? expectedType = scenario.TypeFilter switch
            {
                "CPF" => RefundAlertKeyType.Cpf,
                "Domínio" => RefundAlertKeyType.Domain,
                _ => null
            };

            var expectedFiltered = seeded
                .Where(a => !RetentionPolicy.IsExpired(a.LastRefundAtUtc, now, 12))
                .Where(a => !expectedType.HasValue || a.KeyType == expectedType.Value)
                .OrderByDescending(a => a.LastRefundAtUtc)
                .ThenByDescending(a => a.Id)
                .ToList();

            var expectedPage = expectedFiltered
                .Skip((scenario.Page - 1) * scenario.PageSize)
                .Take(scenario.PageSize)
                .ToList();

            // Verifica total, contagem na página, ordenação decrescente, filtro de tipo e truncamento de hash
            var totalOk = data.TotalCount == expectedFiltered.Count;
            var countOk = data.Items.Count == expectedPage.Count && data.Items.Count <= scenario.PageSize;
            var orderOk = true;
            for (var i = 1; i < data.Items.Count; i++)
            {
                if (data.Items[i - 1].LastRefundAtUtc < data.Items[i].LastRefundAtUtc)
                {
                    orderOk = false;
                    break;
                }
            }

            var typeOk = string.IsNullOrEmpty(scenario.TypeFilter)
                || data.Items.All(it => it.KeyType == scenario.TypeFilter);

            var cpfTruncationOk = true;
            var noFullHashLeaked = true;
            foreach (var src in seeded.Where(s => s.KeyType == RefundAlertKeyType.Cpf))
            {
                if (serializedJson.Contains(src.KeyValue, StringComparison.OrdinalIgnoreCase))
                {
                    noFullHashLeaked = false;
                    break;
                }
            }

            foreach (var it in data.Items.Where(x => x.KeyType == "CPF"))
            {
                var matchingSrc = seeded.Single(s => s.Id == it.Id);
                if (it.KeyValue != matchingSrc.KeyValue[..8])
                {
                    cpfTruncationOk = false;
                    break;
                }
            }

            return (totalOk && countOk && orderOk && typeOk && cpfTruncationOk && noFullHashLeaked)
                .ToProperty()
                .Label($"total={totalOk} ({data.TotalCount}/{expectedFiltered.Count}), count={countOk}, order={orderOk}, type={typeOk}, trunc={cpfTruncationOk}, noLeak={noFullHashLeaked}");
        }

        public sealed record AlertSeedSpec(RefundAlertKeyType KeyType, bool IsExpired, int DaysAgoActive);
        public sealed record AlertListScenario(AlertSeedSpec[] Items, string? TypeFilter, int Page, int PageSize);

        public static class AlertListScenarioArb
        {
            public static Arbitrary<AlertListScenario> Arbitrary()
            {
                var specGen = from kt in Gen.Elements(RefundAlertKeyType.Cpf, RefundAlertKeyType.Domain)
                              from exp in Arb.Generate<bool>()
                              from days in Gen.Choose(0, 360)
                              select new AlertSeedSpec(kt, exp, days);

                var gen = from count in Gen.Choose(0, 12)
                          from items in Gen.ArrayOf(count, specGen)
                          from typeFilter in Gen.Elements<string?>(null, "CPF", "Domínio")
                          from page in Gen.Choose(1, 3)
                          from pageSize in Gen.Elements(2, 5, 50)
                          select new AlertListScenario(items, typeFilter, page, pageSize);

                return gen.ToArbitrary();
            }
        }
    }
}
