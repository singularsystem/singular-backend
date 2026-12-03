using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Services;

namespace SingularSystem.Jobs
{
    /// <summary>
    /// Job recorrente <c>checkout-reconcile</c> (a cada 5 min — Req 7.6, Task 4.3).
    /// Detecta registros <see cref="CheckoutAuditEvent"/> com <c>Result = "aceito"</c> cujo enfileiramento
    /// inicial falhou (sem log <c>CheckoutJobEnqueued</c> e sem <c>ProcessedCheckoutEvent</c> correspondente)
    /// e re-enfileira o <see cref="IProcessCheckoutEventJob"/> a partir do payload cifrado retido.
    /// </summary>
    public sealed class CheckoutReconcileJob
    {
        private readonly AppDbContext _db;
        private readonly ICheckoutJobScheduler _jobScheduler;
        private readonly ICheckoutAuditTrailService _auditTrail;
        private readonly ILogger<CheckoutReconcileJob> _logger;

        public CheckoutReconcileJob(
            AppDbContext db,
            ICheckoutJobScheduler jobScheduler,
            ICheckoutAuditTrailService auditTrail,
            ILogger<CheckoutReconcileJob> logger)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
            _auditTrail = auditTrail ?? throw new ArgumentNullException(nameof(auditTrail));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<int> ExecuteAsync(CancellationToken cancellationToken = default)
        {
            var acceptedEvents = await _db.CheckoutAuditEvents
                .AsNoTracking()
                .Where(e => e.Result == CheckoutAuditEvent.ResultAceito)
                .OrderBy(e => e.ReceivedAtUtc)
                .ToListAsync(cancellationToken);

            if (acceptedEvents.Count == 0)
            {
                return 0;
            }

            var enqueuedAuditIds = new HashSet<Guid>(
                await _db.Logs
                    .AsNoTracking()
                    .Where(l => l.Source == CheckoutAuditTrailService.LogSource &&
                                (l.EntityType == CheckoutAuditTrailService.CategoryJobEnqueued ||
                                 l.EntityType == CheckoutAuditTrailService.CategoryJobTerminalFailure))
                    .Select(l => l.EntityID)
                    .ToListAsync(cancellationToken));

            var processedKeys = new HashSet<(string Gateway, string OrderId, string EventType)>(
                (await _db.ProcessedCheckoutEvents
                    .AsNoTracking()
                    .Select(p => new { p.Gateway, p.ExternalOrderId, p.EventType })
                    .ToListAsync(cancellationToken))
                .Select(p => (p.Gateway, p.ExternalOrderId, p.EventType)));

            var reEnqueuedCount = 0;

            foreach (var audit in acceptedEvents)
            {
                if (enqueuedAuditIds.Contains(audit.Id))
                {
                    continue;
                }

                if (processedKeys.Contains((audit.Gateway, audit.ExternalOrderId, audit.EventType)))
                {
                    continue;
                }

                var key = new CheckoutIdempotencyKey(audit.Gateway, audit.ExternalOrderId, audit.EventType);
                var deterministicJobId = CheckoutJobIds.ForEvent(key.Gateway, key.ExternalOrderId, key.EventType);

                try
                {
                    var enqueuedId = _jobScheduler.EnqueueProcessEvent(audit.Id, key);

                    await _auditTrail.RecordDiagnosticAsync(
                        category: CheckoutAuditTrailService.CategoryJobEnqueued,
                        externalOrderId: audit.ExternalOrderId,
                        auditEventId: audit.Id,
                        action: deterministicJobId,
                        status: "re_enqueued",
                        message: $"Evento reconciliado e re-enfileirado (JobId={enqueuedId}).",
                        cancellationToken: cancellationToken);

                    await _auditTrail.RecordDiagnosticAsync(
                        category: CheckoutAuditTrailService.CategoryReconcile,
                        externalOrderId: audit.ExternalOrderId,
                        auditEventId: audit.Id,
                        action: "Reconcile",
                        status: "enqueued",
                        message: $"Reconciliação disparou job para evento retido {audit.Id}.",
                        cancellationToken: cancellationToken);

                    reEnqueuedCount++;
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "checkout-reconcile: falha ao re-enfileirar evento {AuditEventId}.",
                        audit.Id);
                }
            }

            return reEnqueuedCount;
        }
    }
}
