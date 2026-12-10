using System;
using System.Globalization;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Models.Entities;
using SingularSystem.Services.TrialQuota;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class TrialQuota403ResponsePropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 9: Forma da resposta de cota excedida
        // Validates: Requirements 2.1
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ExceededInputArb) })]
        public Property Exceeded_403_response_has_exact_contract_and_iso8601_utc_8th_day(ExceededInput input)
        {
            var limit = TrialQuotaLimits.For(input.OpType);
            var expectedTrialEnd = input.FirstActivatedAtUtc.AddDays(7);

            var result = new TrialQuotaReservationResult(
                TrialReservationOutcome.Denied,
                ReservationId: null,
                Limit: limit,
                UsedCount: limit,
                TrialEndsAtUtc: expectedTrialEnd,
                ReservationExpiresAtUtc: null);

            var ex = result.ToExceededException(input.OpType);
            var response = ex.ToResponse();

            var expectedOpStr = input.OpType == TrialOperationType.Ia ? "IA" : "PDF";
            var parsedIso = DateTimeOffset.TryParse(
                response.TrialEndsAtUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsedDto);

            var ok = !response.Success
                && response.Code == "TRIAL_QUOTA_EXCEEDED"
                && response.ErrorCode == "TRIAL_QUOTA_EXCEEDED"
                && !string.IsNullOrWhiteSpace(response.Message)
                && response.OperationType == expectedOpStr
                && response.Limit == limit
                && response.UsedCount == limit
                && parsedIso
                && parsedDto.Offset == TimeSpan.Zero
                && parsedDto.UtcDateTime == expectedTrialEnd;

            return ok.ToProperty()
                .Label($"code={response.Code}, op={response.OperationType}, limit={response.Limit}, used={response.UsedCount}, end={response.TrialEndsAtUtc}");
        }

        public sealed record ExceededInput(TrialOperationType OpType, DateTime FirstActivatedAtUtc);

        public static class ExceededInputArb
        {
            public static Arbitrary<ExceededInput> Arbitrary()
            {
                var baseDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var gen = from op in Gen.Elements(TrialOperationType.Ia, TrialOperationType.Pdf)
                          from mins in Gen.Choose(0, 365 * 24 * 60)
                          select new ExceededInput(op, baseDate.AddMinutes(mins));
                return gen.ToArbitrary();
            }
        }
    }
}
