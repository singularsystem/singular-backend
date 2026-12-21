using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 7.7: Property 16 — Isolamento por (Gateway, ProductId) e gateway padrão configurável,
    /// mais validação de preservação de migrações e UNMAPPED_PRODUCT para a Greenn.
    /// Validates: Requirements 8.3, 8.4, 8.5, 8.7, 8.8, 9.3, 11.2
    /// </summary>
    public sealed class CheckoutProductPlanResolverIsolationPropertyTests
    {
        // Feature: migracao-gateway-greenn, Property 16: O resolver de plano isola por (Gateway, ProductId) e usa o gateway padrão configurável quando ausente
        // Validates: Requirements 8.3, 8.4, 8.5, 9.3
        [Fact]
        public void Resolver_isolates_by_Gateway_and_ProductId_and_uses_configurable_DefaultGateway()
        {
            using var harness = new CheckoutTestHarness();

            Prop.ForAll(
                Arb.Default.PositiveInt(),
                Arb.Default.Bool(),
                (seed, defaultIsGreenn) =>
                {
                    var sharedProductId = $"offer-{seed.Get % 10000}";
                    var defaultGateway = defaultIsGreenn ? "Greenn" : "Kiwify";
                    var otherGateway = defaultIsGreenn ? "Kiwify" : "Greenn";

                    var envJson = JsonSerializer.Serialize(new object[]
                    {
                        // Entrada SEM campo gateway -> deve herdar Checkout:DefaultGateway (nunca "Kiwify" fixo no código)
                        new { productId = sharedProductId, planType = "Golden", periodMonths = 3 },
                        // Entrada explícita para o outro gateway com o MESMO productId -> plano distinto
                        new { gateway = otherGateway, productId = sharedProductId, planType = "Standard", periodMonths = 1 }
                    });

                    var options = new CheckoutOptions
                    {
                        DefaultGateway = defaultGateway,
                        ProductPlanMap = envJson
                    };

                    var resolver = new CheckoutProductPlanResolver(harness.Db, Options.Create(options));

                    var resolvedDefault = resolver.ResolveAsync(defaultGateway, sharedProductId).GetAwaiter().GetResult();
                    var resolvedOther = resolver.ResolveAsync(otherGateway, sharedProductId).GetAwaiter().GetResult();
                    var resolvedUnknown = resolver.ResolveAsync("OutroGateway", sharedProductId).GetAwaiter().GetResult();

                    var ok = resolvedDefault is not null
                        && resolvedDefault.PlanType == PlanType.Golden
                        && resolvedDefault.PeriodMonths == 3
                        && resolvedOther is not null
                        && resolvedOther.PlanType == PlanType.Standard
                        && resolvedOther.PeriodMonths == 1
                        && resolvedUnknown is null;

                    return ok.ToProperty()
                        .Label($"defaultGw={defaultGateway} sharedId={sharedProductId}");
                }).QuickCheckThrowOnFailure();
        }

        [Fact]
        public async Task Migrations_preserve_existing_rows_keep_3_seed_plans_and_never_contain_DeleteData()
        {
            using var harness = new CheckoutTestHarness();

            // 1. Seed HasData dos 3 planos Kiwify continua presente sem remoção destrutiva
            var seeded = await harness.Db.CheckoutProductPlanMaps.AsNoTracking().ToListAsync();
            Assert.Contains(seeded, m => m.Gateway == "Kiwify" && m.ProductId == "kiwify-plan-standard");
            Assert.Contains(seeded, m => m.Gateway == "Kiwify" && m.ProductId == "kiwify-plan-golden");
            Assert.Contains(seeded, m => m.Gateway == "Kiwify" && m.ProductId == "kiwify-plan-empresa");

            // 2. Inserção paralela de entradas Greenn e Kiwify em CheckoutProductPlanMap e ProcessedCheckoutEvent convive intacta
            harness.Db.CheckoutProductPlanMaps.Add(new CheckoutProductPlanMap
            {
                Id = Guid.NewGuid(),
                Gateway = "Greenn",
                ProductId = "Pw0iIh",
                PlanType = PlanType.Standard,
                QuotaDocuments = 5,
                DefaultMaxUsers = 0,
                Role = "AutonomousProfessional,Teacher",
                PeriodMonths = 1
            });
            harness.Db.ProcessedCheckoutEvents.AddRange(
                new ProcessedCheckoutEvent
                {
                    Id = Guid.NewGuid(),
                    Gateway = "Kiwify",
                    ExternalOrderId = "ord-shared-1",
                    EventType = "order_approved",
                    ProcessedAtUtc = DateTime.UtcNow
                },
                new ProcessedCheckoutEvent
                {
                    Id = Guid.NewGuid(),
                    Gateway = "Greenn",
                    ExternalOrderId = "ord-shared-1",
                    EventType = "order_approved",
                    ProcessedAtUtc = DateTime.UtcNow
                });
            await harness.Db.SaveChangesAsync();

            Assert.Equal(2, await harness.Db.ProcessedCheckoutEvents.CountAsync());
            // Produto Kiwify não resolve para Greenn
            Assert.Null(await harness.PlanResolver.ResolveAsync("Greenn", "kiwify-plan-standard"));
            // Produto Greenn resolve para Greenn e não para Kiwify
            Assert.NotNull(await harness.PlanResolver.ResolveAsync("Greenn", "Pw0iIh"));
            Assert.Null(await harness.PlanResolver.ResolveAsync("Kiwify", "Pw0iIh"));

            // 3. Nenhuma migração em SingularSystem/Migrations contém DeleteData
            var migrationsDir = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "SingularSystem", "Migrations"));
            if (Directory.Exists(migrationsDir))
            {
                foreach (var file in Directory.GetFiles(migrationsDir, "*.cs"))
                {
                    var content = await System.IO.File.ReadAllTextAsync(file);
                    Assert.DoesNotContain("DeleteData(", content);
                }
            }
        }

        [Fact]
        public async Task Unmapped_Greenn_product_throws_UNMAPPED_PRODUCT_with_zero_partial_provisioning()
        {
            using var harness = new CheckoutTestHarness();

            var ev = new CheckoutEvent
            {
                Gateway = "Greenn",
                ExternalOrderId = "10999999",
                ExternalSubscriptionId = "619999",
                EventType = CheckoutEventType.OrderApproved,
                BuyerEmail = "unmapped.greenn@example.com",
                BuyerName = "Sem Mapa",
                ProductId = "offer-inexistente"
            };

            var ex = await Assert.ThrowsAsync<CheckoutNonTransientException>(() =>
                harness.ProvisioningService.ProvisionApprovedOrderInTransactionAsync(ev));

            Assert.Equal("UNMAPPED_PRODUCT", ex.FailureCode);
            Assert.Empty(harness.Db.Users);
            Assert.Empty(harness.Db.PlanSubscriptions);
        }
    }
}
