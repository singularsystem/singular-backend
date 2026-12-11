using System;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Services;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.Admin
{
    public sealed class ExtendSubscriptionPropertyTests
    {
        private static readonly SubscriptionStatus[] AllStatuses =
        {
            SubscriptionStatus.Active,
            SubscriptionStatus.PastDue,
            SubscriptionStatus.Suspended,
            SubscriptionStatus.Cancelled
        };

        // Feature: modulo-5-painel-admin-plataforma, Property 5: Estender vigência nunca altera o status
        // Validates: Requirements 9.1, 9.2, 9.3, 9.4, 9.6
        [Property(MaxTest = 100)]
        public Property Extend_never_changes_status_and_expiration_job_respects_new_EndDate(
            PositiveInt statusSeed,
            PositiveInt dateCaseSeed,
            PositiveInt daysSeed)
        {
            using var fx = new AdminServiceTestFixture();

            var initialStatus = AllStatuses[statusSeed.Get % AllStatuses.Length];
            var now = DateTime.UtcNow;
            var startDate = now.AddDays(-20);
            var originalEndDate = now.AddDays(-2);

            var dateCase = dateCaseSeed.Get % 3;
            var newEndDate = dateCase switch
            {
                0 => startDate.AddDays(-1), // <= StartDate -> 400
                1 => now.AddMinutes(-10),   // <= now (but > StartDate) -> 400
                _ => now.AddDays((daysSeed.Get % 90) + 1) // Future -> 200
            };

            var admin = fx.CreateUser("admin-ext", "admin@singularsystem.com.br", "Admin", null);
            var tenantId = "tenant-ext-1";
            fx.CreateUser(tenantId, "owner@ex.com", "Owner", null);

            var sub = new PlanSubscription
            {
                ID = Guid.NewGuid(),
                TenantId = tenantId,
                PlanType = PlanType.Standard,
                Status = initialStatus,
                QuotaDocuments = 5,
                MaxUsers = 0,
                StartDate = startDate,
                EndDate = originalEndDate,
                CreatedAt = startDate
            };
            fx.Db.PlanSubscriptions.Add(sub);
            fx.Db.SaveChanges();

            if (initialStatus == SubscriptionStatus.Cancelled)
            {
                try
                {
                    fx.Service.ExtendAsync(
                        tenantId,
                        new ExtendRequest(newEndDate, "Tentativa em assinatura cancelada.", sub.ConcurrencyStamp),
                        admin.Id,
                        "corr-1").GetAwaiter().GetResult();
                    return false.ToProperty().Label("Cancelled should throw 409");
                }
                catch (AdminOperationException ex)
                {
                    var persisted = fx.Db.PlanSubscriptions.AsNoTracking().SingleAsync(s => s.ID == sub.ID).GetAwaiter().GetResult();
                    return (ex.StatusCode == 409 &&
                            persisted.Status == SubscriptionStatus.Cancelled &&
                            persisted.EndDate == originalEndDate).ToProperty();
                }
            }

            if (newEndDate <= startDate || newEndDate <= now)
            {
                try
                {
                    fx.Service.ExtendAsync(
                        tenantId,
                        new ExtendRequest(newEndDate, "Tentativa com data inválida.", sub.ConcurrencyStamp),
                        admin.Id,
                        "corr-1").GetAwaiter().GetResult();
                    return false.ToProperty().Label("Invalid date should throw 400");
                }
                catch (AdminOperationException ex)
                {
                    var persisted = fx.Db.PlanSubscriptions.AsNoTracking().SingleAsync(s => s.ID == sub.ID).GetAwaiter().GetResult();
                    return (ex.StatusCode == 400 &&
                            persisted.Status == initialStatus &&
                            persisted.EndDate == originalEndDate).ToProperty();
                }
            }

            // Valid future date on non-Cancelled subscription
            var result = fx.Service.ExtendAsync(
                tenantId,
                new ExtendRequest(newEndDate, "Extensão de prazo acordada comercialmente.", sub.ConcurrencyStamp),
                admin.Id,
                "corr-1").GetAwaiter().GetResult();

            var statusUnchanged = result.Tenant.Status == initialStatus &&
                                  result.Tenant.EndDate == newEndDate;

            // Verify SubscriptionExpirationService considers the new EndDate and does NOT expire it
            var expSvc = new SubscriptionExpirationService(
                fx.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
                new CapturingLogger<SubscriptionExpirationService>());
            var (expired, suspended) = expSvc.ProcessExpirationsCoreAsync(fx.Db, now).GetAwaiter().GetResult();

            var afterJob = fx.Db.PlanSubscriptions.AsNoTracking().SingleAsync(s => s.ID == sub.ID).GetAwaiter().GetResult();
            var jobRespectedNewEndDate = expired == 0 && suspended == 0 && afterJob.Status == initialStatus;

            return (statusUnchanged && jobRespectedNewEndDate).ToProperty()
                .Label($"status={initialStatus}, unchanged={statusUnchanged}, jobOk={jobRespectedNewEndDate}");
        }
    }
}
