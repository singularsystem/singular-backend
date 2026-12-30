using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SingularSystem.Domain.Audit;

namespace SingularSystem.Infrastructure.Interceptors
{
    public sealed class SecurityAuditImmutabilityInterceptor : SaveChangesInterceptor
    {
        public static readonly SecurityAuditImmutabilityInterceptor Instance = new();

        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData,
            InterceptionResult<int> result)
        {
            EnsureAppendOnly(eventData.Context);
            return base.SavingChanges(eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            EnsureAppendOnly(eventData.Context);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        private static void EnsureAppendOnly(DbContext? context)
        {
            if (context is null) return;

            var mutated = context.ChangeTracker.Entries<SecurityAuditEvent>()
                .Any(e => e.State is EntityState.Modified or EntityState.Deleted);

            if (mutated)
            {
                throw new InvalidOperationException(
                    "SecurityAuditEvent é imutável (insert-only): atualizações e exclusões não são suportadas.");
            }
        }
    }
}
