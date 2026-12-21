using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 7.11: Property 20 — Cancelamento da Greenn com CurrentSaleStatus diferente de refunded nunca altera a assinatura.
    /// Validates: Requirements 4.6, 6.21
    /// </summary>
    public sealed class GreennCancelBySaleStatusPropertyTests
    {
        // Feature: migracao-gateway-greenn, Property 20: Cancelamento da Greenn com CurrentSaleStatus diferente de refunded nunca altera a assinatura
        // Validates: Requirements 4.6, 6.21
        [Fact]
        public void Greenn_contract_canceled_suspends_if_and_only_if_CurrentSaleStatus_is_refunded()
        {
            using var harness = new CheckoutTestHarness();
            var seq = 0;

            Prop.ForAll(
                Arb.Default.Byte(),
                Arb.Default.Byte(),
                Arb.Default.PositiveInt(),
                (statusChoice, oldStatusChoice, seed) =>
                {
                    var i = ++seq;
                    string? currentSaleStatus = (statusChoice % 7) switch
                    {
                        0 => "refunded",
                        1 => "REFUNDED",
                        2 => "paid",
                        3 => "waiting_payment",
                        4 => null,
                        5 => "",
                        _ => $"custom_{seed.Get % 100}"
                    };

                    string oldStatus = (oldStatusChoice % 5) switch
                    {
                        0 => "processing",
                        1 => "paid",
                        2 => "trialing",
                        3 => "pending_payment",
                        _ => "created"
                    };

                    var expectSuspension = string.Equals(currentSaleStatus?.Trim(), "refunded", StringComparison.OrdinalIgnoreCase);

                    var contractId = 600000 + i;
                    var saleId = 10900000 + i;
                    var initialEndDate = new DateTime(2027, 1, 15, 19, 32, 27, DateTimeKind.Utc);

                    var sub = new PlanSubscription
                    {
                        ID = Guid.NewGuid(),
                        TenantId = $"tenant-p20-{i}",
                        PlanType = PlanType.Standard,
                        Status = SubscriptionStatus.Active,
                        QuotaDocuments = 5,
                        ExternalPaymentId = contractId.ToString(),
                        StartDate = new DateTime(2026, 12, 15, 19, 32, 27, DateTimeKind.Utc),
                        EndDate = initialEndDate,
                        CreatedAt = new DateTime(2026, 12, 15, 19, 32, 27, DateTimeKind.Utc)
                    };
                    harness.Db.PlanSubscriptions.Add(sub);
                    harness.Db.SaveChanges();

                    object currentSaleObj = currentSaleStatus is null
                        ? new { id = saleId }
                        : new { id = saleId, status = currentSaleStatus };

                    var payloadObj = new
                    {
                        type = "contract",
                        @event = "contractUpdated",
                        oldStatus,
                        currentStatus = "canceled",
                        currentSale = currentSaleObj,
                        contract = new { id = contractId },
                        client = new { email = $"p20.{i}@example.com", name = "Cliente P20" }
                    };

                    var rawBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadObj));
                    var audit = harness.AuditTrail
                        .RecordReceptionAsync("Greenn", saleId.ToString(), "subscription_canceled", null, "aceito", rawBytes)
                        .GetAwaiter()
                        .GetResult();

                    var emailsBefore = harness.Scheduler.EnqueuedEmails.Count;
                    harness.ProcessJob.ExecuteAsync(audit.Id, $"job-p20-{i}").GetAwaiter().GetResult();

                    var reloaded = harness.Db.PlanSubscriptions.Single(s => s.ID == sub.ID);
                    var suspensionEmails = harness.Scheduler.EnqueuedEmails
                        .Skip(emailsBefore)
                        .Count(e => e.EmailType == CheckoutEmailType.Suspension);
                    var refundRecords = harness.Db.RefundRecords.Count();

                    bool ok;
                    if (expectSuspension)
                    {
                        ok = reloaded.Status == SubscriptionStatus.Suspended
                            && suspensionEmails == 1
                            && refundRecords == 0;
                    }
                    else
                    {
                        ok = reloaded.Status == SubscriptionStatus.Active
                            && reloaded.EndDate == initialEndDate
                            && suspensionEmails == 0
                            && refundRecords == 0;
                    }

                    return ok.ToProperty()
                        .Label($"CurrentSaleStatus='{currentSaleStatus ?? "<null>"}' oldStatus='{oldStatus}' => Status={reloaded.Status}, Emails={suspensionEmails}, Refunds={refundRecords}");
                }).QuickCheckThrowOnFailure();
        }
    }
}
