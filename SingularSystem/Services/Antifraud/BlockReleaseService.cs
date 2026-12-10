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
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services.Antifraud
{
    public enum BlockReleaseStatus
    {
        Created = 201,
        ReusedOrAlreadyProvisioned = 200,
        InvalidInput = 400,
        NotFound = 404,
        RefundedConflict = 409,
        ReprocessFailed = 500
    }

    public sealed record ReprocessedPurchaseItem(
        string ExternalOrderId,
        string Outcome);

    public sealed record BlockReleaseResult(
        BlockReleaseStatus Status,
        Guid? GrantId = null,
        DateTime? GrantedAtUtc = null,
        string? HashCpfPrefix = null,
        IReadOnlyList<ReprocessedPurchaseItem>? Reprocessed = null,
        string? ErrorCode = null,
        string? Message = null,
        string? InvalidParameter = null);

    public interface IBlockReleaseService
    {
        /// <summary>
        /// Cria (ou reaproveita de forma idempotente) uma <see cref="BlockReleaseGrant"/> a partir de uma
        /// <see cref="BlockedPurchase"/> identificada por <paramref name="externalOrderId"/>, registra auditoria
        /// imutável com data UTC, Admin e motivo, e reprocessa a compra de origem e as demais pendentes do mesmo
        /// <c>Hash_CPF</c> com <c>BlockedAtUtc &lt;= GrantedAtUtc</c> (Req 9.1–9.10, 9.13, Properties 26 e 33).
        /// </summary>
        Task<BlockReleaseResult> CreateAsync(
            string? externalOrderId,
            string? reason,
            string adminUserId,
            CancellationToken cancellationToken = default);
    }

    public sealed class BlockReleaseService : IBlockReleaseService
    {
        public const int MaxReasonLength = 500;
        public const string CategoryBlockReleaseGrant = "CheckoutBlockReleaseGrant";
        public const string CodeAlreadyRefunded = "BLOCKED_PURCHASE_ALREADY_REFUNDED";
        public const string CodeReprocessFailed = "BLOCK_RELEASE_REPROCESS_FAILED";
        public const string AlreadyRefundedMessage = "A conta não pode ser criada para uma compra reembolsada.";

        private readonly AppDbContext _db;
        private readonly IBlockedPurchaseReprocessor _reprocessor;
        private readonly IOptionsMonitor<CheckoutOptions> _optionsMonitor;
        private readonly ICheckoutJobScheduler? _jobScheduler;
        private readonly ICheckoutAuditTrailService? _auditTrail;
        private readonly ILogger<BlockReleaseService> _logger;
        private readonly TimeProvider _timeProvider;

        public BlockReleaseService(
            AppDbContext db,
            IBlockedPurchaseReprocessor reprocessor,
            IOptionsMonitor<CheckoutOptions> optionsMonitor,
            ICheckoutJobScheduler? jobScheduler = null,
            ICheckoutAuditTrailService? auditTrail = null,
            ILogger<BlockReleaseService>? logger = null,
            TimeProvider? timeProvider = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _reprocessor = reprocessor ?? throw new ArgumentNullException(nameof(reprocessor));
            _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
            _jobScheduler = jobScheduler;
            _auditTrail = auditTrail;
            _logger = logger ?? NullLogger<BlockReleaseService>.Instance;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public async Task<BlockReleaseResult> CreateAsync(
            string? externalOrderId,
            string? reason,
            string adminUserId,
            CancellationToken cancellationToken = default)
        {
            // 1. Validação 400 antes de qualquer acesso a dados (Design 5.1)
            if (string.IsNullOrWhiteSpace(externalOrderId))
            {
                return new BlockReleaseResult(
                    BlockReleaseStatus.InvalidInput,
                    Message: "Parâmetro inválido: 'externalOrderId' é obrigatório.",
                    InvalidParameter: "externalOrderId");
            }

            if (string.IsNullOrWhiteSpace(reason) || reason.Length > MaxReasonLength)
            {
                return new BlockReleaseResult(
                    BlockReleaseStatus.InvalidInput,
                    Message: $"Parâmetro inválido: 'reason' deve conter entre 1 e {MaxReasonLength} caracteres e não pode ser apenas espaços.",
                    InvalidParameter: "reason");
            }

            var normalizedOrderId = externalOrderId.Trim();
            var trimmedReason = reason.Trim();
            var normalizedAdminId = string.IsNullOrWhiteSpace(adminUserId) ? "admin" : adminUserId.Trim();

            // 2. Localiza BlockedPurchase de origem (404 se inexistente ou já anonimizada sem HashCpf)
            var origin = await _db.BlockedPurchases
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.ExternalOrderId == normalizedOrderId, cancellationToken);

            if (origin is null || string.IsNullOrWhiteSpace(origin.HashCpf))
            {
                return new BlockReleaseResult(
                    BlockReleaseStatus.NotFound,
                    Message: "Compra bloqueada não encontrada para o ExternalOrderId informado.");
            }

            var hashCpf = origin.HashCpf;
            var hashPrefix = TruncateHashPrefix(hashCpf);
            var options = _optionsMonitor.CurrentValue ?? new CheckoutOptions();
            var monthsToExpire = Math.Max(1, options.Retention?.MonthsToExpire ?? RetentionPolicy.DefaultMonthsToExpire);
            var now = _timeProvider.GetUtcNow().UtcDateTime;

            // 3. Reaproveita BlockReleaseGrant válida se ela já cobre todos os RefundRecord da janela; senão cria nova
            var existingGrants = await _db.BlockReleaseGrants
                .AsNoTracking()
                .Where(g => g.HashCpf == hashCpf)
                .OrderByDescending(g => g.GrantedAtUtc)
                .ToListAsync(cancellationToken);

            var latestValidGrant = existingGrants
                .FirstOrDefault(g => !RetentionPolicy.IsExpired(g.GrantedAtUtc, now, monthsToExpire));

            var refundsForHash = await _db.RefundRecords
                .AsNoTracking()
                .Where(r => r.HashCpf == hashCpf)
                .ToListAsync(cancellationToken);

            var hasPosteriorRefund = latestValidGrant is not null && refundsForHash.Any(r =>
            {
                var occurredUtc = RetentionPolicy.NormalizeUtc(r.OccurredAtUtc);
                return !RetentionPolicy.IsExpired(occurredUtc, now, monthsToExpire)
                    && occurredUtc > RetentionPolicy.NormalizeUtc(latestValidGrant.GrantedAtUtc);
            });

            BlockReleaseGrant effectiveGrant;
            bool createdNewGrant;

            if (latestValidGrant is not null && !hasPosteriorRefund)
            {
                effectiveGrant = latestValidGrant;
                createdNewGrant = false;
            }
            else
            {
                effectiveGrant = new BlockReleaseGrant
                {
                    Id = Guid.NewGuid(),
                    HashCpf = hashCpf,
                    ExternalOrderId = origin.ExternalOrderId,
                    AdminUserId = normalizedAdminId,
                    Reason = trimmedReason,
                    GrantedAtUtc = now
                };

                _db.BlockReleaseGrants.Add(effectiveGrant);
                await _db.SaveChangesAsync(cancellationToken);
                createdNewGrant = true;

                // Auditoria imutável com data UTC, Admin e motivo (sem CPF em claro nem hash completo!)
                await RecordGrantAuditAsync(effectiveGrant, hashPrefix, cancellationToken);
            }

            var reprocessed = new List<ReprocessedPurchaseItem>();

            // 4. Reprocessa a BlockedPurchase de origem
            var originResult = await _reprocessor.ReprocessAsync(origin.Id, normalizedAdminId, cancellationToken);
            reprocessed.Add(new ReprocessedPurchaseItem(origin.ExternalOrderId, originResult.Outcome.ToString()));

            if (originResult.Outcome == ReprocessOutcome.Failed)
            {
                // Grant é mantido (imutável); retry agendado no Hangfire (Req 9.10)
                _jobScheduler?.EnqueueReprocessBlockedPurchase(origin.Id, normalizedAdminId);

                return new BlockReleaseResult(
                    Status: BlockReleaseStatus.ReprocessFailed,
                    GrantId: effectiveGrant.Id,
                    GrantedAtUtc: effectiveGrant.GrantedAtUtc,
                    HashCpfPrefix: hashPrefix,
                    Reprocessed: reprocessed,
                    ErrorCode: CodeReprocessFailed,
                    Message: originResult.ErrorDiagnostic ?? "Falha ao reprocessar a compra bloqueada; nova tentativa foi enfileirada.");
            }

            // 5. Reprocessa demais compras pendentes do mesmo HashCpf com BlockedAtUtc <= GrantedAtUtc (ordem crescente),
            //    cada uma em sua própria transação; falha em uma não impede as demais (Design 5.1).
            var grantedCutoff = RetentionPolicy.NormalizeUtc(effectiveGrant.GrantedAtUtc);
            var otherPendings = await _db.BlockedPurchases
                .AsNoTracking()
                .Where(b =>
                    b.Id != origin.Id &&
                    b.HashCpf == hashCpf &&
                    b.RefundedAtUtc == null &&
                    b.ProvisionedAtUtc == null)
                .OrderBy(b => b.BlockedAtUtc)
                .ThenBy(b => b.Id)
                .ToListAsync(cancellationToken);

            foreach (var pending in otherPendings)
            {
                if (RetentionPolicy.NormalizeUtc(pending.BlockedAtUtc) > grantedCutoff)
                {
                    continue;
                }

                var pendingResult = await _reprocessor.ReprocessAsync(pending.Id, normalizedAdminId, cancellationToken);
                reprocessed.Add(new ReprocessedPurchaseItem(pending.ExternalOrderId, pendingResult.Outcome.ToString()));

                if (pendingResult.Outcome == ReprocessOutcome.Failed)
                {
                    _jobScheduler?.EnqueueReprocessBlockedPurchase(pending.Id, normalizedAdminId);
                }
            }

            // 6. Se a origem já estava devolvida -> 409 mantendo o grant e o resultado das pendentes (Design 5.1)
            if (originResult.Outcome == ReprocessOutcome.RefundedConflict)
            {
                return new BlockReleaseResult(
                    Status: BlockReleaseStatus.RefundedConflict,
                    GrantId: effectiveGrant.Id,
                    GrantedAtUtc: effectiveGrant.GrantedAtUtc,
                    HashCpfPrefix: hashPrefix,
                    Reprocessed: reprocessed,
                    ErrorCode: CodeAlreadyRefunded,
                    Message: AlreadyRefundedMessage);
            }

            var status = createdNewGrant && originResult.Outcome == ReprocessOutcome.Provisioned
                ? BlockReleaseStatus.Created
                : BlockReleaseStatus.ReusedOrAlreadyProvisioned;

            return new BlockReleaseResult(
                Status: status,
                GrantId: effectiveGrant.Id,
                GrantedAtUtc: effectiveGrant.GrantedAtUtc,
                HashCpfPrefix: hashPrefix,
                Reprocessed: reprocessed,
                Message: status == BlockReleaseStatus.Created
                    ? "Liberação criada e compra reprocessada com sucesso."
                    : "Liberação válida aplicada e reprocessamento concluído.");
        }

        public static string TruncateHashPrefix(string? hashCpf)
        {
            if (string.IsNullOrWhiteSpace(hashCpf))
            {
                return string.Empty;
            }

            var trimmed = hashCpf.Trim();
            return trimmed.Length <= 8 ? trimmed : trimmed[..8];
        }

        private async Task RecordGrantAuditAsync(
            BlockReleaseGrant grant,
            string hashPrefix,
            CancellationToken cancellationToken)
        {
            _logger.LogInformation(
                "BlockReleaseGrant criada: GrantId={GrantId}, ExternalOrderId={OrderId}, HashPrefix={HashPrefix}, Admin={Admin}.",
                grant.Id, grant.ExternalOrderId, hashPrefix, grant.AdminUserId);

            if (_auditTrail is null)
            {
                return;
            }

            Guid? actorGuid = Guid.TryParse(grant.AdminUserId, out var parsed) ? parsed : null;
            var detailsJson = JsonSerializer.Serialize(new
            {
                grantId = grant.Id,
                externalOrderId = grant.ExternalOrderId,
                hashCpfPrefix = hashPrefix,
                adminUserId = grant.AdminUserId,
                reason = grant.Reason,
                grantedAtUtc = grant.GrantedAtUtc.ToString("O")
            });

            await _auditTrail.RecordDiagnosticAsync(
                category: CategoryBlockReleaseGrant,
                externalOrderId: grant.ExternalOrderId,
                auditEventId: grant.Id,
                action: "CreateBlockReleaseGrant",
                status: "granted",
                message: $"Liberação de bloqueio concedida por {grant.AdminUserId} (prefixo {hashPrefix}): {grant.Reason}",
                logLevel: "Info",
                detailsJson: detailsJson,
                actorUserId: actorGuid,
                cancellationToken: cancellationToken);
        }
    }

    public static class BlockReleaseServiceCollectionExtensions
    {
        public static IServiceCollection AddBlockReleaseService(this IServiceCollection services)
        {
            services.AddScoped<IBlockReleaseService, BlockReleaseService>();
            return services;
        }
    }
}
