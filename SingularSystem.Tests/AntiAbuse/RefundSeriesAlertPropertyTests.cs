using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Configuration;
using SingularSystem.Models.Entities;
using SingularSystem.Services.Antifraud;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class RefundSeriesAlertPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private int _seq;

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 19: Alerta de reembolso em série é criado/atualizado exatamente quando a contagem na janela atinge o limite
        // Validates: Requirements 5.1, 5.2, 5.3, 5.4, 5.5, 5.6, 5.7, 5.11, 5.12, 7.2
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(AlertScenarioArb) })]
        public Property Refund_series_alert_is_created_and_updated_according_to_window_and_rules(AlertScenario scenario)
        {
            var id = Interlocked.Increment(ref _seq);
            var hashCpf = $"{id:x64}"[..64];
            var domain = scenario.UseCommonDomain
                ? scenario.CommonDomainVariant
                : $"clinica-{id}.edu.br";

            var svc = new RefundSeriesAlertService(
                _harness.Db,
                new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions()),
                auditTrail: _harness.AuditTrail);

            var baseTime = new DateTime(2024, 1, 15, 12, 0, 0, DateTimeKind.Utc);
            var currentTime = baseTime;
            var allInserted = new List<RefundRecord>();

            bool cpfAlertEverCreated = false;
            bool domainAlertEverCreated = false;
            int expectedLastCpfCount = 0;
            int expectedLastDomainCount = 0;

            for (var i = 0; i < scenario.Events.Length; i++)
            {
                var ev = scenario.Events[i];
                currentTime = currentTime.AddDays(ev.DaysAfterPrevious);

                var record = new RefundRecord
                {
                    Id = Guid.NewGuid(),
                    ExternalOrderId = $"ord-p19-{id}-{i}",
                    TenantId = $"t-p19-{id}-{i}",
                    HashCpf = ev.IncludeCpf ? hashCpf : null,
                    EmailDomain = ev.IncludeDomain ? domain.ToLowerInvariant() : null,
                    Origin = ev.Origin,
                    OccurredAtUtc = currentTime
                };

                _harness.Db.RefundRecords.Add(record);
                _harness.Db.SaveChanges();
                allInserted.Add(record);

                svc.EvaluateAsync(record).GetAwaiter().GetResult();

                if (record.Origin == RefundOrigin.Reembolso)
                {
                    var windowStart = currentTime.AddMonths(-12);

                    if (record.HashCpf is not null)
                    {
                        var inWindowCpf = allInserted
                            .Where(r => r.Origin == RefundOrigin.Reembolso
                                     && r.HashCpf == hashCpf
                                     && r.OccurredAtUtc >= windowStart
                                     && r.OccurredAtUtc <= currentTime)
                            .ToList();

                        if (inWindowCpf.Count >= 2)
                        {
                            cpfAlertEverCreated = true;
                            expectedLastCpfCount = inWindowCpf.Count;
                        }
                    }

                    if (record.EmailDomain is not null && !scenario.UseCommonDomain)
                    {
                        var inWindowDom = allInserted
                            .Where(r => r.Origin == RefundOrigin.Reembolso
                                     && r.EmailDomain == domain.ToLowerInvariant()
                                     && r.OccurredAtUtc >= windowStart
                                     && r.OccurredAtUtc <= currentTime)
                            .ToList();

                        if (inWindowDom.Count >= 2)
                        {
                            domainAlertEverCreated = true;
                            expectedLastDomainCount = inWindowDom.Count;
                        }
                    }
                }
            }

            var cpfAlerts = _harness.Db.RefundSeriesAlerts.AsNoTracking()
                .Where(a => a.KeyType == RefundAlertKeyType.Cpf && a.KeyValue == hashCpf)
                .ToList();

            var domainAlerts = _harness.Db.RefundSeriesAlerts.AsNoTracking()
                .Where(a => a.KeyType == RefundAlertKeyType.Domain && a.KeyValue == domain.ToLowerInvariant())
                .ToList();

            // Unicidade por (KeyType, KeyValue)
            if (cpfAlerts.Count > 1 || domainAlerts.Count > 1)
            {
                return false.ToProperty().Label($"Duplicidade de alerta: cpf={cpfAlerts.Count}, domain={domainAlerts.Count}");
            }

            // Domínio comum nunca gera alerta de domínio (case-insensitive)
            if (scenario.UseCommonDomain && domainAlerts.Count != 0)
            {
                return false.ToProperty().Label($"Domínio comum {domain} gerou alerta indevidamente!");
            }

            // Alerta de CPF existe sse em algum momento houve >= 2 reembolsos (não chargeback) na janela de 12 meses
            if (cpfAlertEverCreated != (cpfAlerts.Count == 1))
            {
                return false.ToProperty().Label($"CPF alert mismatch: expected={cpfAlertEverCreated}, actual={cpfAlerts.Count}");
            }

            if (cpfAlerts.Count == 1)
            {
                var alert = cpfAlerts[0];
                var orderIds = JsonSerializer.Deserialize<List<string>>(alert.ExternalOrderIdsJson) ?? new();
                if (alert.RefundCount != expectedLastCpfCount || orderIds.Count != expectedLastCpfCount)
                {
                    return false.ToProperty().Label($"CPF alert count mismatch: expected={expectedLastCpfCount}, actual={alert.RefundCount}, ids={orderIds.Count}");
                }
            }

            // Alerta de domínio privado existe sse em algum momento houve >= 2 reembolsos na janela
            if (!scenario.UseCommonDomain && domainAlertEverCreated != (domainAlerts.Count == 1))
            {
                return false.ToProperty().Label($"Domain alert mismatch: expected={domainAlertEverCreated}, actual={domainAlerts.Count}");
            }

            if (domainAlerts.Count == 1)
            {
                var alert = domainAlerts[0];
                var orderIds = JsonSerializer.Deserialize<List<string>>(alert.ExternalOrderIdsJson) ?? new();
                if (alert.RefundCount != expectedLastDomainCount || orderIds.Count != expectedLastDomainCount)
                {
                    return false.ToProperty().Label($"Domain alert count mismatch: expected={expectedLastDomainCount}, actual={alert.RefundCount}");
                }
            }

            return true.ToProperty();
        }

        public sealed record RefundEventInput(int DaysAfterPrevious, RefundOrigin Origin, bool IncludeCpf, bool IncludeDomain);

        public sealed record AlertScenario(bool UseCommonDomain, string CommonDomainVariant, RefundEventInput[] Events);

        public static class AlertScenarioArb
        {
            public static Arbitrary<AlertScenario> Arbitrary()
            {
                var commonVariants = new[]
                {
                    "gmail.com", "GMAIL.COM", "Hotmail.com", "OUTLOOK.COM", "yahoo.com.br", "icloud.com", "uol.com.br"
                };

                var evGen = from days in Gen.Elements(0, 1, 10, 60, 180, 365, 400)
                            from origin in Gen.Elements(RefundOrigin.Reembolso, RefundOrigin.Reembolso, RefundOrigin.Chargeback)
                            from incCpf in Gen.Elements(true, true, false)
                            from incDom in Gen.Elements(true, true, false)
                            select new RefundEventInput(days, origin, incCpf, incDom);

                var gen = from useCommon in Arb.Generate<bool>()
                          from variant in Gen.Elements(commonVariants)
                          from count in Gen.Choose(1, 6)
                          from events in Gen.ArrayOf(count, evGen)
                          select new AlertScenario(useCommon, variant, events);

                return gen.ToArbitrary();
            }
        }
    }
}
