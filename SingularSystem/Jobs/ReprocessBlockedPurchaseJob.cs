using System;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Services.Antifraud;

namespace SingularSystem.Jobs
{
    public interface IReprocessBlockedPurchaseJob
    {
        Task ExecuteAsync(Guid blockedPurchaseId, string? adminUserId, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Job Hangfire de retry do reprocessamento de Compra_Bloqueada após liberação pelo Admin (Req 9.10):
    /// fila <c>checkout</c>, 3 tentativas com backoff.
    /// </summary>
    [Queue(CheckoutJobIds.CheckoutQueue)]
    [AutomaticRetry(Attempts = 3, DelaysInSeconds = new[] { 30, 60, 120 })]
    public sealed class ReprocessBlockedPurchaseJob : IReprocessBlockedPurchaseJob
    {
        private readonly IBlockedPurchaseReprocessor _reprocessor;
        private readonly ILogger<ReprocessBlockedPurchaseJob> _logger;

        public ReprocessBlockedPurchaseJob(
            IBlockedPurchaseReprocessor reprocessor,
            ILogger<ReprocessBlockedPurchaseJob>? logger = null)
        {
            _reprocessor = reprocessor ?? throw new ArgumentNullException(nameof(reprocessor));
            _logger = logger ?? NullLogger<ReprocessBlockedPurchaseJob>.Instance;
        }

        public async Task ExecuteAsync(
            Guid blockedPurchaseId,
            string? adminUserId,
            CancellationToken cancellationToken = default)
        {
            var result = await _reprocessor.ReprocessAsync(blockedPurchaseId, adminUserId, cancellationToken);

            if (result.Outcome == ReprocessOutcome.Failed)
            {
                _logger.LogWarning(
                    "ReprocessBlockedPurchaseJob: tentativa falhou para BlockedPurchaseId={BlockedId}, ExternalOrderId={OrderId} ({Reason}). Sinalizando retry.",
                    blockedPurchaseId, result.ExternalOrderId, result.ErrorDiagnostic);

                throw new InvalidOperationException(
                    $"Falha ao reprocessar BlockedPurchase {blockedPurchaseId}: {result.ErrorDiagnostic}");
            }

            _logger.LogInformation(
                "ReprocessBlockedPurchaseJob: concluído para BlockedPurchaseId={BlockedId} com desfecho {Outcome}.",
                blockedPurchaseId, result.Outcome);
        }
    }

    public static class ReprocessBlockedPurchaseJobServiceCollectionExtensions
    {
        public static IServiceCollection AddReprocessBlockedPurchaseJob(this IServiceCollection services)
        {
            services.AddScoped<IReprocessBlockedPurchaseJob, ReprocessBlockedPurchaseJob>();
            return services;
        }
    }
}
