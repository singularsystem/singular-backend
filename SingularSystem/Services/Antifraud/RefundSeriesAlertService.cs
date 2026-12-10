using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services.Antifraud
{
    public interface IRefundSeriesAlertService
    {
        /// <summary>
        /// Avalia se o RefundRecord recém-criado (somente origem Reembolso) atingiu o Limite_Alerta (2)
        /// na Janela_Alerta de 12 meses (início e fim inclusivos). Nunca propaga exceções (Req 5.8).
        /// </summary>
        Task EvaluateAsync(RefundRecord createdRecord, CancellationToken cancellationToken = default);
    }

    public sealed class RefundSeriesAlertService : IRefundSeriesAlertService
    {
        public const int AlertThreshold = 2;
        public const string CategoryAlertEvaluationFailure = "CheckoutRefundAlertFailure";

        private readonly AppDbContext _db;
        private readonly IOptionsMonitor<CheckoutOptions> _optionsMonitor;
        private readonly ICheckoutAuditTrailService? _auditTrail;
        private readonly ILogger<RefundSeriesAlertService> _logger;

        /// <summary>
        /// Hook de teste opcional para simular falhas na avaliação de alerta (Property 20).
        /// </summary>
        internal Action<RefundRecord>? OnBeforeEvaluateForTesting { get; set; }

        public RefundSeriesAlertService(
            AppDbContext db,
            IOptionsMonitor<CheckoutOptions> optionsMonitor,
            ICheckoutAuditTrailService? auditTrail = null,
            ILogger<RefundSeriesAlertService>? logger = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
            _auditTrail = auditTrail;
            _logger = logger ?? NullLogger<RefundSeriesAlertService>.Instance;
        }

        public async Task EvaluateAsync(RefundRecord createdRecord, CancellationToken cancellationToken = default)
        {
            if (createdRecord is null)
            {
                return;
            }

            // Req 5.12: somente Origem_Registro = Reembolso conta para o alerta; chargeback nunca conta
            if (createdRecord.Origin != RefundOrigin.Reembolso)
            {
                return;
            }

            try
            {
                OnBeforeEvaluateForTesting?.Invoke(createdRecord);

                var windowEnd = NormalizeUtc(createdRecord.OccurredAtUtc);
                var windowStart = windowEnd.AddMonths(-12);

                if (!string.IsNullOrWhiteSpace(createdRecord.HashCpf))
                {
                    await EvaluateKeyAsync(
                        RefundAlertKeyType.Cpf,
                        createdRecord.HashCpf.Trim().ToLowerInvariant(),
                        windowStart,
                        windowEnd,
                        cancellationToken);
                }

                if (!string.IsNullOrWhiteSpace(createdRecord.EmailDomain))
                {
                    var normalizedDomain = createdRecord.EmailDomain.Trim().ToLowerInvariant();
                    if (!IsCommonDomain(normalizedDomain))
                    {
                        await EvaluateKeyAsync(
                            RefundAlertKeyType.Domain,
                            normalizedDomain,
                            windowStart,
                            windowEnd,
                            cancellationToken);
                    }
                }
            }
            catch (Exception ex)
            {
                // Req 5.8, Property 20: captura e registra falha sem reverter a transação do reembolso
                _logger.LogWarning(
                    "Falha ao avaliar Alerta_Reembolso_Série para ExternalOrderId={OrderId} Exception={ExceptionType}.",
                    createdRecord.ExternalOrderId, ex.GetType().Name);

                if (_auditTrail is not null)
                {
                    try
                    {
                        await _auditTrail.RecordDiagnosticAsync(
                            category: CategoryAlertEvaluationFailure,
                            externalOrderId: createdRecord.ExternalOrderId,
                            auditEventId: null,
                            action: "EvaluateSeriesAlert",
                            status: "failed",
                            message: $"Falha ao avaliar alerta de reembolso em série ({ex.GetType().Name}). Reembolso preservado.",
                            logLevel: "Warning",
                            cancellationToken: CancellationToken.None);
                    }
                    catch
                    {
                        // Nunca propaga exceção do diagnóstico
                    }
                }
            }
        }

        private async Task EvaluateKeyAsync(
            RefundAlertKeyType keyType,
            string keyValue,
            DateTime windowStart,
            DateTime windowEnd,
            CancellationToken ct)
        {
            IQueryable<RefundRecord> query = _db.RefundRecords
                .AsNoTracking()
                .Where(r =>
                    r.Origin == RefundOrigin.Reembolso &&
                    r.OccurredAtUtc >= windowStart &&
                    r.OccurredAtUtc <= windowEnd);

            query = keyType == RefundAlertKeyType.Cpf
                ? query.Where(r => r.HashCpf == keyValue)
                : query.Where(r => r.EmailDomain == keyValue);

            var inWindow = await query
                .OrderBy(r => r.OccurredAtUtc)
                .ThenBy(r => r.ExternalOrderId)
                .ToListAsync(ct);

            // Req 5.5: se contagem < 2, mantém alerta existente intacto como histórico e não cria novo
            if (inWindow.Count < AlertThreshold)
            {
                return;
            }

            var orderIds = inWindow
                .Select(r => r.ExternalOrderId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var orderIdsJson = JsonSerializer.Serialize(orderIds);
            var firstRefundAt = NormalizeUtc(inWindow.Min(r => r.OccurredAtUtc));
            var lastRefundAt = NormalizeUtc(inWindow.Max(r => r.OccurredAtUtc));

            var existing = await _db.RefundSeriesAlerts
                .FirstOrDefaultAsync(a => a.KeyType == keyType && a.KeyValue == keyValue, ct);

            if (existing is null)
            {
                _db.RefundSeriesAlerts.Add(new RefundSeriesAlert
                {
                    Id = Guid.NewGuid(),
                    KeyType = keyType,
                    KeyValue = keyValue,
                    RefundCount = inWindow.Count,
                    ExternalOrderIdsJson = orderIdsJson,
                    FirstRefundAtUtc = firstRefundAt,
                    LastRefundAtUtc = lastRefundAt
                });
            }
            else
            {
                existing.RefundCount = inWindow.Count;
                existing.ExternalOrderIdsJson = orderIdsJson;
                existing.FirstRefundAtUtc = firstRefundAt;
                existing.LastRefundAtUtc = lastRefundAt;
            }

            await _db.SaveChangesAsync(ct);
        }

        public bool IsCommonDomain(string normalizedDomain)
        {
            var domains = (_optionsMonitor.CurrentValue ?? new CheckoutOptions()).GetEffectiveCommonEmailDomains();
            foreach (var d in domains)
            {
                if (!string.IsNullOrWhiteSpace(d) &&
                    string.Equals(d.Trim(), normalizedDomain, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static DateTime NormalizeUtc(DateTime dt) =>
            dt.Kind == DateTimeKind.Utc
                ? dt
                : DateTime.SpecifyKind(dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt, DateTimeKind.Utc);
    }

    public static class RefundSeriesAlertServiceCollectionExtensions
    {
        public static IServiceCollection AddRefundSeriesAlertService(this IServiceCollection services)
        {
            services.AddScoped<IRefundSeriesAlertService, RefundSeriesAlertService>();
            return services;
        }
    }
}
