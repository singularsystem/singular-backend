using System;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;

namespace SingularSystem.Tests.Admin
{
    public sealed class ReactivateEndDatePropertyTests
    {
        public enum EndDateKind { Null, Past, Future }

        // Feature: modulo-5-painel-admin-plataforma, Property 5b: Reativar nunca deixa a assinatura em Active com vigência vencida
        // Validates: Requirements 8.3, 8.13
        [Property(MaxTest = 100)]
        public Property Reactivate_succeeds_iff_resulting_EndDate_is_null_or_future(
            bool isSuspended,
            PositiveInt currentEndKindSeed,
            PositiveInt newEndKindSeed)
        {
            using var fx = new AdminServiceTestFixture();

            var initialStatus = isSuspended ? SubscriptionStatus.Suspended : SubscriptionStatus.PastDue;
            var currentEndKind = (EndDateKind)(currentEndKindSeed.Get % 3);
            var newEndKind = (EndDateKind)(newEndKindSeed.Get % 3); // Null means omitted

            var now = DateTime.UtcNow;
            DateTime? currentEndDate = currentEndKind switch
            {
                EndDateKind.Null => null,
                EndDateKind.Past => now.AddDays(-5),
                EndDateKind.Future => now.AddDays(15),
                _ => null
            };

            DateTime? newEndDate = newEndKind switch
            {
                EndDateKind.Null => null,
                EndDateKind.Past => now.AddDays(-1),
                EndDateKind.Future => now.AddDays(30),
                _ => null
            };

            var admin = fx.CreateUser("admin-1", "admin@singularsystem.com.br", "Admin", null);
            var tenantId = "tenant-enddate-1";
            fx.CreateUser(tenantId, "owner@ex.com", "Owner", null);

            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = tenantId,
                PlanType = PlanType.Standard,
                Status = initialStatus,
                QuotaDocuments = 5,
                MaxUsers = 0,
                StartDate = now.AddDays(-30),
                EndDate = currentEndDate,
                CreatedAt = now.AddDays(-30)
            };
            fx.Db.PlanSubscriptions.Add(sub);
            fx.Db.SaveChanges();

            var resultingEndDate = newEndDate ?? currentEndDate;
            var shouldSucceed = resultingEndDate is null || resultingEndDate.Value > now;

            if (shouldSucceed)
            {
                var res = fx.Service.ReactivateAsync(
                    tenantId,
                    new StatusActionRequest("Reativação válida com vigência adequada.", sub.ConcurrencyStamp, newEndDate),
                    admin.Id,
                    "corr-1").GetAwaiter().GetResult();

                var persisted = fx.Db.PlanSubscriptions.AsNoTracking().SingleAsync(s => s.ID == sub.ID).GetAwaiter().GetResult();
                var ok = res.Tenant.Status == SubscriptionStatus.Active &&
                         persisted.Status == SubscriptionStatus.Active &&
                         (persisted.EndDate is null || persisted.EndDate.Value > DateTime.UtcNow.AddSeconds(-5));

                return ok.ToProperty().Label($"expected=success, actualStatus={persisted.Status}");
            }
            else
            {
                try
                {
                    fx.Service.ReactivateAsync(
                        tenantId,
                        new StatusActionRequest("Tentativa de reativação com vigência vencida.", sub.ConcurrencyStamp, newEndDate),
                        admin.Id,
                        "corr-1").GetAwaiter().GetResult();
                    return false.ToProperty().Label("Expected END_DATE_IN_PAST but succeeded");
                }
                catch (AdminOperationException ex)
                {
                    var persisted = fx.Db.PlanSubscriptions.AsNoTracking().SingleAsync(s => s.ID == sub.ID).GetAwaiter().GetResult();
                    var unchanged = ex.StatusCode == 409 &&
                                    ex.ErrorCode == "END_DATE_IN_PAST" &&
                                    persisted.Status == initialStatus &&
                                    persisted.EndDate == currentEndDate;
                    return unchanged.ToProperty().Label($"code={ex.ErrorCode}, status={persisted.Status}");
                }
            }
        }
    }
}
