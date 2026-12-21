using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SingularSystem.Tests.Checkout
{
    /// <summary>
    /// Carregador das 12 fixtures sanitizadas dos Payloads_Reais da Fase 0 da Greenn (Req 1.5, 1.7, 1.8, 13.13).
    /// </summary>
    public static class GreennFixtures
    {
        public const string Pix01ContractCreatedPending = "pix-01-contract-created-pending.json";
        public const string Pix02SaleWaitingPayment = "pix-02-sale-waiting-payment.json";
        public const string Pix03SalePaid = "pix-03-sale-paid.json";
        public const string Pix04ContractPaid = "pix-04-contract-paid.json";
        public const string PixRefund01SaleRefunded = "pix-refund-01-sale-refunded.json";
        public const string PixRefund02ContractCanceled = "pix-refund-02-contract-canceled.json";
        public const string CardRefund01SaleRefunded = "card-refund-01-sale-refunded.json";
        public const string CardRefund02ContractCanceled = "card-refund-02-contract-canceled.json";
        public const string CardCancel01SalePaid = "card-cancel-01-sale-paid.json";
        public const string CardCancel02ContractPaid = "card-cancel-02-contract-paid.json";
        public const string CardCancel03ContractCanceled = "card-cancel-03-contract-canceled.json";
        public const string CardCancel04SaleRefunded = "card-cancel-04-sale-refunded.json";

        public static readonly IReadOnlyList<string> AllFileNames = new[]
        {
            Pix01ContractCreatedPending,
            Pix02SaleWaitingPayment,
            Pix03SalePaid,
            Pix04ContractPaid,
            PixRefund01SaleRefunded,
            PixRefund02ContractCanceled,
            CardRefund01SaleRefunded,
            CardRefund02ContractCanceled,
            CardCancel01SalePaid,
            CardCancel02ContractPaid,
            CardCancel03ContractCanceled,
            CardCancel04SaleRefunded
        };

        public static string GetFixturePath(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                throw new ArgumentException("Nome da fixture é obrigatório.", nameof(fileName));

            var normalized = fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? fileName
                : fileName + ".json";

            var path = Path.Combine(AppContext.BaseDirectory, "Checkout", "Fixtures", "Greenn", normalized);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Fixture da Greenn não encontrada em '{path}'.", path);
            }

            return path;
        }

        public static byte[] LoadBytes(string fileName) => File.ReadAllBytes(GetFixturePath(fileName));

        public static string LoadText(string fileName) => File.ReadAllText(GetFixturePath(fileName), Encoding.UTF8);
    }
}
