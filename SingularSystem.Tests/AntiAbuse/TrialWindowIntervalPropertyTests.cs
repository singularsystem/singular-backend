using System;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Services.TrialQuota;
using SingularSystem.Tests.Checkout;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class TrialWindowIntervalPropertyTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();
        private readonly TrialWindowService _service;

        public TrialWindowIntervalPropertyTests()
        {
            _service = new TrialWindowService(_harness.Db);
        }

        public void Dispose() => _harness.Dispose();

        // Feature: garantia-7-dias-antiabuso, Property 1: Janela do Período_Inicial é um intervalo fechado-aberto de 168 horas
        // Validates: Requirements 1.1
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(WindowCaseArb) })]
        public Property Trial_window_is_closed_open_168_hour_interval(WindowCase testCase)
        {
            var actual = _service.IsWithinTrialWindow(testCase.FirstActivatedAtUtc, testCase.NowUtc);
            var expected = testCase.NowUtc >= testCase.FirstActivatedAtUtc
                && testCase.NowUtc < testCase.FirstActivatedAtUtc.AddHours(168);

            // Checa bordas exatas
            var atStart = _service.IsWithinTrialWindow(testCase.FirstActivatedAtUtc, testCase.FirstActivatedAtUtc);
            var atExactEnd = _service.IsWithinTrialWindow(testCase.FirstActivatedAtUtc, testCase.FirstActivatedAtUtc.AddHours(168));
            var oneTickBeforeEnd = _service.IsWithinTrialWindow(testCase.FirstActivatedAtUtc, testCase.FirstActivatedAtUtc.AddHours(168).AddTicks(-1));

            return (actual == expected && atStart && !atExactEnd && oneTickBeforeEnd).ToProperty()
                .Label($"first={testCase.FirstActivatedAtUtc:O}, now={testCase.NowUtc:O}, actual={actual}, expected={expected}");
        }

        public sealed record WindowCase(DateTime FirstActivatedAtUtc, DateTime NowUtc);

        public static class WindowCaseArb
        {
            public static Arbitrary<WindowCase> Arbitrary()
            {
                var baseDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var firstGen = from days in Gen.Choose(0, 365)
                               from mins in Gen.Choose(0, 1439)
                               select baseDate.AddDays(days).AddMinutes(mins);

                var deltaSecondsGen = Gen.OneOf(
                    Gen.Elements(-3600, -1, 0, 1, 168 * 3600 - 1, 168 * 3600, 168 * 3600 + 1),
                    Gen.Choose(-48 * 3600, 240 * 3600));

                var gen = from first in firstGen
                          from delta in deltaSecondsGen
                          select new WindowCase(first, first.AddSeconds(delta));

                return gen.ToArbitrary();
            }
        }
    }
}
