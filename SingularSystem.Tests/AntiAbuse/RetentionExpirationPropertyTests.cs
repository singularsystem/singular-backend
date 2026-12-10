using System;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Services.Antifraud;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class RetentionExpirationPropertyTests
    {
        // Feature: garantia-7-dias-antiabuso, Property 28: Expiração por Retenção_Máxima é uma função determinística de 12 meses da data de referência
        // Validates: Requirements 13.1, 13.2, 13.3
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ExpirationCaseArb) })]
        public Property Record_expires_iff_reference_plus_12_months_is_less_or_equal_now(ExpirationCase testCase)
        {
            var refUtc = testCase.ReferenceUtc;
            var exactBoundary = refUtc.AddMonths(12);
            var nowUtc = exactBoundary.AddSeconds(testCase.OffsetSecondsFromBoundary);

            var actual = RetentionPolicy.IsExpired(refUtc, nowUtc, monthsToExpire: 12);
            var expected = exactBoundary <= nowUtc;

            // Verifica determinismo e limites exatos: 1s antes = não expirado; exato = expirado; 1s depois = expirado
            var beforeBoundary = RetentionPolicy.IsExpired(refUtc, exactBoundary.AddSeconds(-1), 12);
            var atBoundary = RetentionPolicy.IsExpired(refUtc, exactBoundary, 12);
            var afterBoundary = RetentionPolicy.IsExpired(refUtc, exactBoundary.AddSeconds(1), 12);
            var deterministic = actual == RetentionPolicy.IsExpired(refUtc, nowUtc, 12);

            return (actual == expected && !beforeBoundary && atBoundary && afterBoundary && deterministic)
                .ToProperty()
                .Label($"type={testCase.RecordType}, ref={refUtc:O}, now={nowUtc:O}, actual={actual}, expected={expected}");
        }

        public enum RetentionRecordKind
        {
            RefundRecord,
            RefundSeriesAlert,
            BlockReleaseGrant,
            BlockedPurchase
        }

        public sealed record ExpirationCase(RetentionRecordKind RecordType, DateTime ReferenceUtc, long OffsetSecondsFromBoundary);

        public static class ExpirationCaseArb
        {
            public static Arbitrary<ExpirationCase> Arbitrary()
            {
                var gen = from kind in Gen.Elements(
                              RetentionRecordKind.RefundRecord,
                              RetentionRecordKind.RefundSeriesAlert,
                              RetentionRecordKind.BlockReleaseGrant,
                              RetentionRecordKind.BlockedPurchase)
                          from year in Gen.Choose(2020, 2028)
                          from month in Gen.Choose(1, 12)
                          from day in Gen.Choose(1, DateTime.DaysInMonth(year, month))
                          from hour in Gen.Choose(0, 23)
                          from minute in Gen.Choose(0, 59)
                          from second in Gen.Choose(0, 59)
                          from offset in Gen.OneOf(
                              Gen.Elements(-86400L, -3600L, -1L, 0L, 1L, 3600L, 86400L),
                              Gen.Choose(-10_000_000, 10_000_000).Select(x => (long)x))
                          select new ExpirationCase(kind, new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc), offset);

                return gen.ToArbitrary();
            }
        }
    }
}
