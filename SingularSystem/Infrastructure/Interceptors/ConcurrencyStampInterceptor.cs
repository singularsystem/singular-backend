using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SingularSystem.Domain.Plans;

namespace SingularSystem.Infrastructure.Interceptors
{
    public sealed class ConcurrencyStampInterceptor : SaveChangesInterceptor
    {
        public static readonly ConcurrencyStampInterceptor Instance = new();

        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData,
            InterceptionResult<int> result)
        {
            RotateConcurrencyStamps(eventData.Context);
            return base.SavingChanges(eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            RotateConcurrencyStamps(eventData.Context);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        private static void RotateConcurrencyStamps(DbContext? context)
        {
            if (context is null) return;

            foreach (var entry in context.ChangeTracker.Entries<PlanSubscription>())
            {
                if (entry.State is EntityState.Added or EntityState.Modified)
                {
                    entry.Property(e => e.ConcurrencyStamp).CurrentValue = Guid.NewGuid();
                }
            }
        }
    }
}
