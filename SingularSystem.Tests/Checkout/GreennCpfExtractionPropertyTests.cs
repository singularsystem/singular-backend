using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Configuration;
using SingularSystem.Integrations.Checkout;
using Xunit;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Tasks 3.7 e 3.8: Properties 5 e 6 — Regra dos 11 dígitos de CPF e serialização sem dados sensíveis.
    /// Validates: Requirements 3.8, 3.9, 3.12, 13.4
    /// </summary>
    public sealed class GreennCpfExtractionPropertyTests
    {
        // Feature: migracao-gateway-greenn, Property 5: BuyerCpfRaw é preenchido se e somente se o documento tem exatamente 11 dígitos
        // Validates: Requirements 3.8, 3.9
        [Property(MaxTest = 100)]
        public Property BuyerCpfRaw_is_populated_if_and_only_if_document_has_exactly_11_ascii_digits(
            byte digitCountChoice,
            PositiveInt seed,
            bool addPunctuation)
        {
            var digitCount = (digitCountChoice % 16); // 0..15, inclui 11 (CPF) e 14 (CNPJ)
            var digitsSb = new StringBuilder(digitCount);
            var rawSb = new StringBuilder(digitCount + 8);

            var rng = new System.Random(seed.Get);
            for (var i = 0; i < digitCount; i++)
            {
                var d = (char)('0' + rng.Next(0, 10));
                digitsSb.Append(d);
                rawSb.Append(d);
                if (addPunctuation && (i == 2 || i == 5)) rawSb.Append('.');
                if (addPunctuation && i == 8) rawSb.Append('-');
                if (addPunctuation && i == 11) rawSb.Append('/');
            }

            if (addPunctuation)
            {
                rawSb.Insert(0, "CPF: ");
            }

            var expectedDigits = digitsSb.ToString();
            var rawDoc = rawSb.ToString();

            var logger = new CapturingLogger<GreennGatewayAdapter>();
            var adapter = new GreennGatewayAdapter(new GreennCheckoutOptions { WebhookToken = "tok" }, logger);

            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = "sale",
                @event = "saleUpdated",
                currentStatus = "paid",
                sale = new { id = 10001 },
                client = new { email = "cpf@example.com", name = "Teste", cpf_cnpj = rawDoc }
            }));

            var ev = adapter.Parse(payload);

            bool ok;
            if (digitCount == 11)
            {
                ok = ev.BuyerCpfRaw == expectedDigits;
            }
            else
            {
                // Quando ausente ou diferente de 11 dígitos, fica nulo e o log nunca contém o valor do documento
                // (evita falso positivo com o literal "11" da mensagem estática "diferente de 11")
                var noDocInLog = logger.Messages.All(m =>
                    (expectedDigits.Length < 3 || !m.Contains(expectedDigits, StringComparison.Ordinal)) &&
                    (rawDoc.Length < 3 || !m.Contains(rawDoc, StringComparison.Ordinal)));
                ok = ev.BuyerCpfRaw is null && logger.Messages.Count > 0 && noDocInLog;
            }

            return ok.ToProperty()
                .Label($"digitCount={digitCount} rawDoc='{rawDoc}' => BuyerCpfRaw='{ev.BuyerCpfRaw ?? "<null>"}'");
        }

        // Feature: migracao-gateway-greenn, Property 6: CPF bruto e payload bruto nunca aparecem na forma serializada do evento
        // Validates: Requirements 3.12
        [Property(MaxTest = 100)]
        public Property Serialized_CheckoutEvent_never_contains_BuyerCpfRaw_or_RawJson(
            PositiveInt seed)
        {
            var cpfDigits = (10000000000L + (Math.Abs((long)seed.Get * 7919L) % 89999999999L)).ToString();
            var formattedCpf = $"{cpfDigits[..3]}.{cpfDigits[3..6]}.{cpfDigits[6..9]}-{cpfDigits[9..]}";
            var rawMarker = $"RAW_PAYLOAD_SENTINEL_{seed.Get}";

            var adapter = new GreennGatewayAdapter(new GreennCheckoutOptions { WebhookToken = "tok" });
            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = "contract",
                @event = "contractUpdated",
                oldStatus = "created",
                currentStatus = "paid",
                currentSale = new { id = 10900001, status = "paid" },
                contract = new { id = 613001 },
                client = new { email = "p6@example.com", name = "Cliente P6", cpf_cnpj = formattedCpf },
                product = new { id = 213761, type = "SUBSCRIPTION" },
                offer = new { hash = "Pw0iIh" },
                extra_marker = rawMarker
            }));

            var ev = adapter.Parse(payload);
            var serialized = JsonSerializer.Serialize(ev);

            var ok = ev.BuyerCpfRaw == cpfDigits
                && !string.IsNullOrEmpty(ev.RawJson)
                && !serialized.Contains(cpfDigits, StringComparison.Ordinal)
                && !serialized.Contains(formattedCpf, StringComparison.Ordinal)
                && !serialized.Contains(rawMarker, StringComparison.Ordinal)
                && !serialized.Contains("BuyerCpfRaw", StringComparison.OrdinalIgnoreCase)
                && !serialized.Contains("RawJson", StringComparison.OrdinalIgnoreCase);

            return ok.ToProperty()
                .Label($"Serialized event leaked CPF or RawJson: {serialized}");
        }
    }
}
