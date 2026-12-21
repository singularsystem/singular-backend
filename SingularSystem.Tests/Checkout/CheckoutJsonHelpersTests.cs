using System;
using System.Text.Json;
using SingularSystem.Integrations.Checkout;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Task 2.2: Testes unitários de <see cref="CheckoutJsonHelpers"/> (Req 3.13, 3.14).
    /// </summary>
    public sealed class CheckoutJsonHelpersTests
    {
        [Fact]
        public void TryGetPropertyCaseInsensitive_matches_regardless_of_casing_and_returns_false_when_missing()
        {
            using var doc = JsonDocument.Parse("{\"CurrentStatus\":\"paid\",\"Client\":{\"EMAIL\":\"a@b.com\"}}");
            var root = doc.RootElement;

            Assert.True(CheckoutJsonHelpers.TryGetPropertyCaseInsensitive(root, "currentstatus", out var statusEl));
            Assert.Equal("paid", statusEl.GetString());

            Assert.True(CheckoutJsonHelpers.TryGetPropertyCaseInsensitive(root, "CURRENTSTATUS", out _));
            Assert.False(CheckoutJsonHelpers.TryGetPropertyCaseInsensitive(root, "non_existent", out _));
        }

        [Fact]
        public void GetStringCaseInsensitive_reads_numbers_as_text_and_ignores_booleans_or_objects()
        {
            using var doc = JsonDocument.Parse("{\"id\":10900019,\"price\":47.9,\"active\":true,\"nested\":{\"a\":1},\"empty\":null}");
            var root = doc.RootElement;

            Assert.Equal("10900019", CheckoutJsonHelpers.GetStringCaseInsensitive(root, "ID"));
            Assert.Equal("47.9", CheckoutJsonHelpers.GetStringCaseInsensitive(root, "price"));
            Assert.Null(CheckoutJsonHelpers.GetStringCaseInsensitive(root, "active"));
            Assert.Null(CheckoutJsonHelpers.GetStringCaseInsensitive(root, "nested"));
            Assert.Null(CheckoutJsonHelpers.GetStringCaseInsensitive(root, "empty"));
            Assert.Null(CheckoutJsonHelpers.GetStringCaseInsensitive(root, "missing"));
        }

        [Fact]
        public void GetNestedString_reads_nested_string_or_number_and_returns_null_for_missing_path()
        {
            using var doc = JsonDocument.Parse("{\"currentSale\":{\"id\":10905115,\"status\":\"paid\"},\"currentSaleNull\":null}");
            var root = doc.RootElement;

            Assert.Equal("10905115", CheckoutJsonHelpers.GetNestedString(root, "CURRENTSALE", "ID"));
            Assert.Equal("paid", CheckoutJsonHelpers.GetNestedString(root, "currentSale", "Status"));
            Assert.Null(CheckoutJsonHelpers.GetNestedString(root, "currentSaleNull", "id"));
            Assert.Null(CheckoutJsonHelpers.GetNestedString(root, "inexistente", "id"));
            Assert.Null(CheckoutJsonHelpers.GetNestedString(root, "currentSale", "inexistente"));
        }

        [Fact]
        public void TryGetIntCaseInsensitive_and_TryGetNestedInt_handle_numbers_strings_and_missing_paths()
        {
            using var doc = JsonDocument.Parse("{\"a\":42,\"b\":\" 7 \",\"c\":\"not-int\",\"Subscription\":{\"plan\":{\"max_users\":10}}}");
            var root = doc.RootElement;

            Assert.Equal(42, CheckoutJsonHelpers.TryGetIntCaseInsensitive(root, "A"));
            Assert.Equal(7, CheckoutJsonHelpers.TryGetIntCaseInsensitive(root, "B"));
            Assert.Null(CheckoutJsonHelpers.TryGetIntCaseInsensitive(root, "c"));
            Assert.Equal(10, CheckoutJsonHelpers.TryGetNestedInt(root, "subscription", "PLAN", "MAX_USERS"));
            Assert.Null(CheckoutJsonHelpers.TryGetNestedInt(root, "subscription", "missing", "max_users"));
            Assert.Null(CheckoutJsonHelpers.TryGetNestedInt(root, "a", "nested"));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("not-a-date")]
        [InlineData("2026-99-99T00:00:00Z")]
        public void ParseUtc_returns_null_for_invalid_or_empty_dates(string? raw)
        {
            Assert.Null(CheckoutJsonHelpers.ParseUtc(raw));
        }

        [Fact]
        public void ParseUtc_converts_valid_iso_date_to_utc()
        {
            var parsed = CheckoutJsonHelpers.ParseUtc("2026-12-15T13:44:43-03:00");
            Assert.NotNull(parsed);
            Assert.Equal(DateTimeKind.Utc, parsed!.Value.Kind);
            Assert.Equal(new DateTime(2026, 12, 15, 16, 44, 43, DateTimeKind.Utc), parsed.Value);
        }
    }
}
