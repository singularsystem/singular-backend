using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services.Antifraud
{
    public interface IRefundRecordService
    {
        /// <summary>
        /// Grava exatamente 1 RefundRecord por ExternalOrderId (idempotente em reprocessamento — Req 4.1–4.4).
        /// Com Checkout:Chargeback:CountsForBlock = false e origin = Chargeback, retorna null sem gravar (Req 4.10).
        /// Nunca persiste CPF em claro nem SourceIp (Req 3.5, 4.2).
        /// </summary>
        Task<RefundRecord?> RecordAsync(
            CheckoutEvent checkoutEvent,
            string? tenantId,
            string? hashCpf,
            string? emailDomain,
            RefundOrigin origin,
            CancellationToken cancellationToken = default);
    }

    public sealed class RefundRecordService : IRefundRecordService
    {
        public const string CategoryAntifraudDiagnostic = "CheckoutAntifraudDiagnostic";

        private readonly AppDbContext _db;
        private readonly IOptionsMonitor<CheckoutOptions> _optionsMonitor;
        private readonly ICheckoutAuditTrailService? _auditTrail;
        private readonly ILogger<RefundRecordService> _logger;

        public RefundRecordService(
            AppDbContext db,
            IOptionsMonitor<CheckoutOptions> optionsMonitor,
            ICheckoutAuditTrailService? auditTrail = null,
            ILogger<RefundRecordService>? logger = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
            _auditTrail = auditTrail;
            _logger = logger ?? NullLogger<RefundRecordService>.Instance;
        }

        public async Task<RefundRecord?> RecordAsync(
            CheckoutEvent checkoutEvent,
            string? tenantId,
            string? hashCpf,
            string? emailDomain,
            RefundOrigin origin,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);

            var externalOrderId = checkoutEvent.ExternalOrderId?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(externalOrderId))
            {
                throw new ArgumentException("ExternalOrderId é obrigatório para gravar RefundRecord.", nameof(checkoutEvent));
            }

            // Req 4.10: leitura dinâmica por IOptionsMonitor (sem reinício)
            var countsForBlock = _optionsMonitor.CurrentValue?.Chargeback?.CountsForBlock ?? true;
            if (origin == RefundOrigin.Chargeback && !countsForBlock)
            {
                await RecordDiagnosticSafeAsync(
                    externalOrderId,
                    "chargeback_not_recorded",
                    "chargeback não registrado: Checkout:Chargeback:CountsForBlock desligado",
                    cancellationToken);
                return null;
            }

            // Idempotência por ExternalOrderId (Req 4.3): preserva valores originais (inclusive Origin)
            var existing = await _db.RefundRecords
                .FirstOrDefaultAsync(r => r.ExternalOrderId == externalOrderId, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            var safeHashCpf = string.IsNullOrWhiteSpace(hashCpf) ? null : hashCpf.Trim().ToLowerInvariant();
            var safeDomain = string.IsNullOrWhiteSpace(emailDomain)
                ? null
                : emailDomain.Trim().ToLowerInvariant();
            if (safeDomain is not null && safeDomain.Length > BuyerIdentityNormalizer.MaxEmailDomainLength)
            {
                safeDomain = safeDomain[..BuyerIdentityNormalizer.MaxEmailDomainLength];
            }

            // Diagnósticos de campos ausentes sem expor nenhum dado pessoal (Req 4.9, 7.1)
            if (safeHashCpf is null)
            {
                if (origin == RefundOrigin.Chargeback)
                {
                    await RecordDiagnosticSafeAsync(
                        externalOrderId,
                        "chargeback_without_cpf",
                        "chargeback sem CPF, sem efeito no bloqueio",
                        cancellationToken);
                }
                else
                {
                    await RecordDiagnosticSafeAsync(
                        externalOrderId,
                        "missing_field_cpf",
                        BuyerIdentityNormalizer.BuildMissingFieldDiagnostic("Customer.CPF", externalOrderId),
                        cancellationToken);
                }
            }

            if (safeDomain is null)
            {
                await RecordDiagnosticSafeAsync(
                    externalOrderId,
                    "missing_field_email",
                    BuyerIdentityNormalizer.BuildMissingFieldDiagnostic("Customer.email", externalOrderId),
                    cancellationToken);
            }

            var occurredAtUtc = checkoutEvent.ReceivedAtUtc.Kind == DateTimeKind.Utc
                ? checkoutEvent.ReceivedAtUtc
                : DateTime.SpecifyKind(checkoutEvent.ReceivedAtUtc.ToUniversalTime(), DateTimeKind.Utc);

            var record = new RefundRecord
            {
                Id = Guid.NewGuid(),
                ExternalOrderId = externalOrderId,
                TenantId = string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim(),
                HashCpf = safeHashCpf,
                EmailDomain = safeDomain,
                Origin = origin,
                OccurredAtUtc = occurredAtUtc
            };

            _db.RefundRecords.Add(record);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "RefundRecord gravado: ExternalOrderId={OrderId} Origin={Origin} HasHashCpf={HasHash} HasDomain={HasDomain}.",
                externalOrderId, origin, safeHashCpf is not null, safeDomain is not null);

            return record;
        }

        private async Task RecordDiagnosticSafeAsync(
            string externalOrderId,
            string status,
            string message,
            CancellationToken ct)
        {
            if (_auditTrail is null)
            {
                return;
            }

            await _auditTrail.RecordDiagnosticAsync(
                category: CategoryAntifraudDiagnostic,
                externalOrderId: externalOrderId,
                auditEventId: null,
                action: "RefundRecord",
                status: status,
                message: message,
                logLevel: "Info",
                cancellationToken: ct);
        }
    }

    public static class RefundRecordServiceCollectionExtensions
    {
        public static IServiceCollection AddRefundRecordService(this IServiceCollection services)
        {
            services.AddScoped<IRefundRecordService, RefundRecordService>();
            return services;
        }
    }
}
