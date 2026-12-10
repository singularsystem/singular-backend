using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Security;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    public sealed class CheckoutDataAndEncryptionTests
    {
        private static AppDbContext CreateInMemoryContext() =>
            new(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"checkout-mig-{Guid.NewGuid()}")
                .Options);

        // Task 3.4: valida modelo, índices únicos, isolamento de ProcessedWebhookEvent e seed default
        [Fact]
        public void ProcessedCheckoutEvent_model_declares_unique_index_and_is_isolated_from_ProcessedWebhookEvent()
        {
            using var context = CreateInMemoryContext();

            var checkoutType = context.Model.FindEntityType(typeof(ProcessedCheckoutEvent));
            var signatureType = context.Model.FindEntityType(typeof(ProcessedWebhookEvent));

            Assert.NotNull(checkoutType);
            Assert.NotNull(signatureType);

            // Tabelas completamente distintas (Req 3.6)
            Assert.Equal("ProcessedCheckoutEvents", checkoutType!.GetTableName());
            Assert.Equal("ProcessedWebhookEvents", signatureType!.GetTableName());
            Assert.NotEqual(checkoutType.GetTableName(), signatureType.GetTableName());

            // Gateway é string (não enum SignatureProvider)
            var gatewayProp = checkoutType.FindProperty(nameof(ProcessedCheckoutEvent.Gateway));
            Assert.NotNull(gatewayProp);
            Assert.Equal(typeof(string), gatewayProp!.ClrType);

            // Índice único sobre (Gateway, ExternalOrderId, EventType)
            var uniqueIndex = checkoutType.GetIndexes().FirstOrDefault(i => i.IsUnique);
            Assert.NotNull(uniqueIndex);
            var columns = uniqueIndex!.Properties.Select(p => p.Name).ToArray();
            Assert.Equal(
                new[]
                {
                    nameof(ProcessedCheckoutEvent.Gateway),
                    nameof(ProcessedCheckoutEvent.ExternalOrderId),
                    nameof(ProcessedCheckoutEvent.EventType)
                },
                columns);
        }

        // Task 3.4: valida UNIQUE real em banco relacional (SQLite impõe constraint UNIQUE real,
        // enquanto InMemory não impõe; valida que a segunda inserção da mesma chave falha com DbUpdateException)
        [Fact]
        public async Task ProcessedCheckoutEvent_enforces_real_unique_constraint_in_relational_database()
        {
            await using var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .Options;

            await using var ctx = new AppDbContext(options);
            await ctx.Database.EnsureCreatedAsync();

            ctx.ProcessedCheckoutEvents.Add(new ProcessedCheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-unique-001",
                EventType = "order_approved",
                ProcessedAtUtc = DateTime.UtcNow
            });
            await ctx.SaveChangesAsync();

            // Mesma chave (Gateway, ExternalOrderId, EventType) -> deve violar UNIQUE
            ctx.ProcessedCheckoutEvents.Add(new ProcessedCheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-unique-001",
                EventType = "order_approved",
                ProcessedAtUtc = DateTime.UtcNow
            });

            await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync());

            // EventType distinto para o mesmo ExternalOrderId -> permitido (Req 3.5)
            ctx.ChangeTracker.Clear();
            ctx.ProcessedCheckoutEvents.Add(new ProcessedCheckoutEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-unique-001",
                EventType = "order_refunded",
                ProcessedAtUtc = DateTime.UtcNow
            });
            await ctx.SaveChangesAsync();

            Assert.Equal(2, await ctx.ProcessedCheckoutEvents.CountAsync());
        }

        [Fact]
        public async Task CheckoutProductPlanMap_seeds_three_defaults_and_enforces_unique_gateway_product()
        {
            await using var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .Options;

            await using var ctx = new AppDbContext(options);
            await ctx.Database.EnsureCreatedAsync();

            var seeds = await ctx.CheckoutProductPlanMaps.OrderBy(m => m.PlanType).ToListAsync();
            Assert.Equal(3, seeds.Count);

            Assert.Equal(PlanType.Standard, seeds[0].PlanType);
            Assert.Equal(5, seeds[0].QuotaDocuments);
            Assert.Equal("AutonomousProfessional,Teacher", seeds[0].Role);

            Assert.Equal(PlanType.Golden, seeds[1].PlanType);
            Assert.Equal(0, seeds[1].QuotaDocuments);
            Assert.Equal("AutonomousProfessional,Teacher", seeds[1].Role);

            Assert.Equal(PlanType.Empresa, seeds[2].PlanType);
            Assert.Equal(0, seeds[2].QuotaDocuments);
            Assert.Equal("SchoolAdmin", seeds[2].Role);

            // Tentativa de duplicar (Gateway, ProductId) deve violar UNIQUE
            ctx.CheckoutProductPlanMaps.Add(new CheckoutProductPlanMap
            {
                Gateway = "Kiwify",
                ProductId = "kiwify-plan-standard",
                PlanType = PlanType.Standard,
                QuotaDocuments = 5,
                Role = "AutonomousProfessional",
                PeriodMonths = 1
            });

            await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync());
        }

        [Fact]
        public async Task CheckoutAuditEvent_rejects_update_and_delete_insert_only_immutability()
        {
            using var ctx = CreateInMemoryContext();
            var protector = new CheckoutPayloadProtector(new EphemeralDataProtectionProvider());

            var ev = new CheckoutAuditEvent
            {
                Gateway = "Kiwify",
                ExternalOrderId = "ord-immutable-1",
                EventType = "order_approved",
                Result = CheckoutAuditEvent.ResultAceito,
                EncryptedPayload = protector.ProtectString("{\"order_id\":\"ord-immutable-1\"}")
            };

            ctx.CheckoutAuditEvents.Add(ev);
            await ctx.SaveChangesAsync();

            // Update deve ser rejeitado
            ev.Result = CheckoutAuditEvent.ResultRejeitado;
            await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.SaveChangesAsync());

            // Delete deve ser rejeitado
            ctx.Entry(ev).State = EntityState.Deleted;
            await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.SaveChangesAsync());
        }

        // Feature: modulo-4-checkout-webhooks-provisionamento, Property 20: Payload cifrado em repouso
        // Validates: Requirements 8.3, 10.4
        [Property(MaxTest = 100)]
        public Property Persisted_payload_is_encrypted_at_rest_and_only_decryptable_with_correct_purpose(NonEmptyString rawBodyInput)
        {
            var plainText = "{\"order_id\":\"ord-enc\",\"payload\":" + System.Text.Json.JsonSerializer.Serialize(rawBodyInput.Get) + "}";
            var plainBytes = Encoding.UTF8.GetBytes(plainText);

            var provider = new EphemeralDataProtectionProvider();
            var protector = new CheckoutPayloadProtector(provider);

            var encryptedBytes = protector.Protect(plainBytes);

            // 1. Os bytes cifrados não podem conter o plaintext
            var containsPlaintext = ContainsSubsequence(encryptedBytes, plainBytes);
            var encryptedAsUtf8 = Encoding.UTF8.GetString(encryptedBytes);
            var containsPlainString = encryptedAsUtf8.Contains(plainText, StringComparison.Ordinal);

            // 2. Descriptografia com o purpose correto recupera o texto exato
            var decrypted = protector.UnprotectToString(encryptedBytes);
            var roundTripOk = string.Equals(decrypted, plainText, StringComparison.Ordinal);

            // 3. Descriptografia com outro purpose ou outro provider DEVE falhar
            var wrongPurposeProtector = provider.CreateProtector("Different.Purpose");
            bool wrongPurposeFailed = false;
            try
            {
                wrongPurposeProtector.Unprotect(encryptedBytes);
            }
            catch (CryptographicException)
            {
                wrongPurposeFailed = true;
            }

            var otherProviderProtector = new CheckoutPayloadProtector(new EphemeralDataProtectionProvider());
            bool otherKeyFailed = false;
            try
            {
                otherProviderProtector.Unprotect(encryptedBytes);
            }
            catch (CryptographicException)
            {
                otherKeyFailed = true;
            }

            return (!containsPlaintext && !containsPlainString && roundTripOk && wrongPurposeFailed && otherKeyFailed)
                .ToProperty()
                .Label($"containsPlain={containsPlaintext}, roundTrip={roundTripOk}, wrongPurposeFailed={wrongPurposeFailed}, otherKeyFailed={otherKeyFailed}");
        }

        private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
        {
            if (needle.Length == 0 || needle.Length > haystack.Length)
                return false;

            for (var i = 0; i <= haystack.Length - needle.Length; i++)
            {
                var match = true;
                for (var j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                    return true;
            }

            return false;
        }
    }
}
