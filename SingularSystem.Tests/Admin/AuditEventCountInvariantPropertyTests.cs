using System;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;

namespace SingularSystem.Tests.Admin
{
    public sealed class AuditEventCountInvariantPropertyTests
    {
        // Feature: modulo-5-painel-admin-plataforma, Property 10: Toda ação mutável concluída gera exatamente um evento de auditoria
        // Validates: Requirements 11.1, 11.9
        [Property(MaxTest = 100)]
        public Property Completed_mutable_actions_count_equals_AdminAuditEvents_count_and_rejections_add_zero(
            PositiveInt[] opSeeds)
        {
            using var fx = new AdminServiceTestFixture();

            var admin = fx.CreateUser("admin-p10", "admin@singularsystem.com.br", "Admin", null);
            var email = $"p10-{Guid.NewGuid():N}@exemplo.com";

            // 1. Always start with CreateTenant (success #1)
            var created = fx.Service.CreateAsync(
                new CreateTenantRequest(
                    email,
                    "Titular P10",
                    PlanType.Standard,
                    DateTime.UtcNow.AddDays(-5),
                    DateTime.UtcNow.AddDays(30),
                    null,
                    null,
                    "Criação inicial válida para testar invariante de auditoria."),
                admin.Id,
                "corr-create").GetAwaiter().GetResult();

            var tenantId = created.Tenant.TenantId;
            var currentStamp = created.Tenant.ConcurrencyStamp;
            var currentPlan = created.Tenant.PlanType;
            var currentStatus = created.Tenant.Status;
            var successCount = 1;

            var ops = (opSeeds ?? Array.Empty<PositiveInt>()).Take(8);
            foreach (var opSeed in ops)
            {
                var op = opSeed.Get % 7;
                try
                {
                    switch (op)
                    {
                        case 0: // Valid ChangeQuota
                        {
                            var res = fx.Service.ChangeQuotaAsync(
                                tenantId,
                                new ChangeQuotaRequest(10 + (opSeed.Get % 20), 2, "Ajuste de cota válido para teste P10.", currentStamp),
                                admin.Id,
                                "corr-op").GetAwaiter().GetResult();
                            currentStamp = res.Tenant.ConcurrencyStamp;
                            successCount++;
                            break;
                        }
                        case 1: // Invalid ChangeQuota (negative -> 400)
                        {
                            fx.Service.ChangeQuotaAsync(
                                tenantId,
                                new ChangeQuotaRequest(-1, 0, "Cota negativa deve ser rejeitada sem auditar.", currentStamp),
                                admin.Id,
                                "corr-op").GetAwaiter().GetResult();
                            successCount++;
                            break;
                        }
                        case 2: // ChangePlan (sometimes same plan -> 409, sometimes different -> 200)
                        {
                            var nextPlan = (opSeed.Get % 2) == 0 ? PlanType.Golden : PlanType.Standard;
                            var res = fx.Service.ChangePlanAsync(
                                tenantId,
                                new ChangePlanRequest(nextPlan, null, null, "Troca de plano no teste de invariante P10.", currentStamp),
                                admin.Id,
                                "corr-op").GetAwaiter().GetResult();
                            currentStamp = res.Tenant.ConcurrencyStamp;
                            currentPlan = res.Tenant.PlanType;
                            successCount++;
                            break;
                        }
                        case 3: // Suspend or Reactivate
                        {
                            var res = currentStatus == SubscriptionStatus.Active
                                ? fx.Service.SuspendAsync(tenantId, new StatusActionRequest("Suspensão válida para invariante P10.", currentStamp), admin.Id, "corr-op").GetAwaiter().GetResult()
                                : fx.Service.ReactivateAsync(tenantId, new StatusActionRequest("Reativação válida para invariante P10.", currentStamp), admin.Id, "corr-op").GetAwaiter().GetResult();
                            currentStamp = res.Tenant.ConcurrencyStamp;
                            currentStatus = res.Tenant.Status;
                            successCount++;
                            break;
                        }
                        case 4: // Invalid transition (same status or invalid reason)
                        {
                            fx.Service.SuspendAsync(
                                tenantId,
                                new StatusActionRequest("curto", currentStamp),
                                admin.Id,
                                "corr-op").GetAwaiter().GetResult();
                            successCount++;
                            break;
                        }
                        case 5: // Valid Extend
                        {
                            var res = fx.Service.ExtendAsync(
                                tenantId,
                                new ExtendRequest(DateTime.UtcNow.AddDays(60 + (opSeed.Get % 30)), "Extensão válida para invariante P10.", currentStamp),
                                admin.Id,
                                "corr-op").GetAwaiter().GetResult();
                            currentStamp = res.Tenant.ConcurrencyStamp;
                            successCount++;
                            break;
                        }
                        case 6: // Invalid Extend (past date -> 400)
                        {
                            fx.Service.ExtendAsync(
                                tenantId,
                                new ExtendRequest(DateTime.UtcNow.AddDays(-2), "Data passada deve falhar sem gerar auditoria.", currentStamp),
                                admin.Id,
                                "corr-op").GetAwaiter().GetResult();
                            successCount++;
                            break;
                        }
                    }
                }
                catch (AdminOperationException)
                {
                    // Expected rejection -> must NOT add AdminAuditEvent
                }
            }

            var persistedEvents = fx.Db.AdminAuditEvents.AsNoTracking()
                .Count(e => e.TenantId == tenantId);

            return (persistedEvents == successCount).ToProperty()
                .Label($"successCount={successCount}, persistedEvents={persistedEvents}, plan={currentPlan}, status={currentStatus}");
        }
    }
}
