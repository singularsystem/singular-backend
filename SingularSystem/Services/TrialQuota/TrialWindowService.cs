using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services.TrialQuota
{
    public interface ITrialWindowService
    {
        /// <summary>
        /// Intervalo fechado-aberto de 168 horas (7 dias): now &gt;= first &amp;&amp; now &lt; first + 168h (Req 1.1).
        /// </summary>
        bool IsWithinTrialWindow(DateTime firstActivatedAtUtc, DateTime nowUtc);

        /// <summary>
        /// Devolve a Data_Primeira_Ativação do Tenant sem alterá-la se já existir;
        /// se nula e há assinatura, preenche com o StartDate da assinatura atual (Req 1.14, 1.16);
        /// devolve nulo se o Tenant não possui nenhuma assinatura (Req 1.10).
        /// </summary>
        Task<DateTime?> GetOrBackfillFirstActivatedAtAsync(string tenantId, CancellationToken ct = default);

        /// <summary>
        /// Define FirstActivatedAt somente se ainda não preenchido; rejeita alteração de valor existente (Req 1.12, 1.14).
        /// </summary>
        void SetFirstActivatedAtIfAbsent(PlanSubscription subscription, DateTime activatedAtUtc);
    }

    public sealed class TrialWindowService : ITrialWindowService
    {
        public static readonly TimeSpan TrialDuration = TimeSpan.FromHours(168);

        private readonly AppDbContext _db;

        public TrialWindowService(AppDbContext db)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
        }

        public bool IsWithinTrialWindow(DateTime firstActivatedAtUtc, DateTime nowUtc)
        {
            var first = NormalizeUtc(firstActivatedAtUtc);
            var now = NormalizeUtc(nowUtc);
            return now >= first && now < first.Add(TrialDuration);
        }

        public async Task<DateTime?> GetOrBackfillFirstActivatedAtAsync(string tenantId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                return null;
            }

            var trimmedTenantId = tenantId.Trim();
            var subscriptions = await _db.PlanSubscriptions
                .Where(s => s.TenantId == trimmedTenantId)
                .ToListAsync(ct);

            if (subscriptions.Count == 0)
            {
                return null;
            }

            var existingFirst = subscriptions
                .Where(s => s.FirstActivatedAt.HasValue)
                .Select(s => NormalizeUtc(s.FirstActivatedAt!.Value))
                .OrderBy(d => d)
                .FirstOrDefault();

            if (existingFirst != default)
            {
                return existingFirst;
            }

            // Req 1.16: se nula no momento da verificação de cota, preenche com o StartDate da assinatura atual
            var currentSub = subscriptions
                .OrderByDescending(s => s.Status == SubscriptionStatus.Active)
                .ThenByDescending(s => s.CreatedAt)
                .First();

            var backfillDate = NormalizeUtc(currentSub.StartDate);
            foreach (var sub in subscriptions.Where(s => !s.FirstActivatedAt.HasValue))
            {
                sub.FirstActivatedAt = backfillDate;
            }

            await _db.SaveChangesAsync(ct);
            return backfillDate;
        }

        public void SetFirstActivatedAtIfAbsent(PlanSubscription subscription, DateTime activatedAtUtc)
        {
            ArgumentNullException.ThrowIfNull(subscription);

            var normalized = NormalizeUtc(activatedAtUtc);
            if (subscription.FirstActivatedAt.HasValue)
            {
                if (NormalizeUtc(subscription.FirstActivatedAt.Value) != normalized)
                {
                    throw new InvalidOperationException(
                        "PlanSubscription.FirstActivatedAt é imutável e não pode ser alterado após preenchido (Req 1.14).");
                }
                return;
            }

            subscription.FirstActivatedAt = normalized;
        }

        private static DateTime NormalizeUtc(DateTime value) =>
            value.Kind == DateTimeKind.Utc
                ? value
                : DateTime.SpecifyKind(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value, DateTimeKind.Utc);
    }

    public static class TrialWindowServiceCollectionExtensions
    {
        public static IServiceCollection AddTrialWindowService(this IServiceCollection services)
        {
            services.AddScoped<ITrialWindowService, TrialWindowService>();
            return services;
        }
    }
}
