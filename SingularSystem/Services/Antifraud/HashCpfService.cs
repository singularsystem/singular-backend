using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;

namespace SingularSystem.Services.Antifraud
{
    public sealed record HashCpfComputationResult(
        string? HashCpf,
        bool SecretMissing,
        bool CpfInvalidOrMissing,
        string? DiagnosticMessage);

    public interface IHashCpfService
    {
        /// <summary>
        /// Calcula HMAC-SHA256 hex minúsculo de 64 caracteres sobre os 11 dígitos do CPF usando Checkout:HashCpfSecret.
        /// Se a chave está ausente/vazia ou CPF ausente/inválido, devolve HashCpf = null e diagnóstico sem CPF (Req 3.4, 3.6, 3.8).
        /// </summary>
        HashCpfComputationResult Compute(string? rawCpf, string? eventIdentifier = null);
    }

    public sealed class HashCpfService : IHashCpfService
    {
        public const string MissingSecretDiagnostic =
            "Configuração ausente: Checkout:HashCpfSecret não configurado; Hash_CPF não calculado.";

        private readonly IOptionsMonitor<CheckoutOptions> _optionsMonitor;

        public HashCpfService(IOptionsMonitor<CheckoutOptions> optionsMonitor)
        {
            _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
        }

        public HashCpfComputationResult Compute(string? rawCpf, string? eventIdentifier = null)
        {
            var secret = _optionsMonitor.CurrentValue?.HashCpfSecret;
            if (string.IsNullOrWhiteSpace(secret))
            {
                return new HashCpfComputationResult(
                    HashCpf: null,
                    SecretMissing: true,
                    CpfInvalidOrMissing: BuyerIdentityNormalizer.ExtractValidCpf(rawCpf) is null,
                    DiagnosticMessage: MissingSecretDiagnostic);
            }

            var validCpf = BuyerIdentityNormalizer.ExtractValidCpf(rawCpf);
            if (validCpf is null)
            {
                var diag = BuyerIdentityNormalizer.BuildMissingFieldDiagnostic(
                    "Customer.CPF",
                    eventIdentifier ?? "unknown");
                return new HashCpfComputationResult(
                    HashCpf: null,
                    SecretMissing: false,
                    CpfInvalidOrMissing: true,
                    DiagnosticMessage: diag);
            }

            var hash = ComputeHmacHex(validCpf, secret);
            return new HashCpfComputationResult(
                HashCpf: hash,
                SecretMissing: false,
                CpfInvalidOrMissing: false,
                DiagnosticMessage: null);
        }

        public static string ComputeHmacHex(string normalizedElevenDigitCpf, string secret)
        {
            if (string.IsNullOrEmpty(normalizedElevenDigitCpf) || normalizedElevenDigitCpf.Length != 11)
            {
                throw new ArgumentException("CPF normalizado deve ter exatamente 11 dígitos.", nameof(normalizedElevenDigitCpf));
            }

            if (string.IsNullOrWhiteSpace(secret))
            {
                throw new ArgumentException("Chave secreta não pode ser vazia.", nameof(secret));
            }

            var keyBytes = Encoding.UTF8.GetBytes(secret);
            var dataBytes = Encoding.UTF8.GetBytes(normalizedElevenDigitCpf);
            var hashBytes = HMACSHA256.HashData(keyBytes, dataBytes);
            return Convert.ToHexString(hashBytes).ToLowerInvariant();
        }
    }

    public static class HashCpfServiceCollectionExtensions
    {
        public static IServiceCollection AddHashCpfService(this IServiceCollection services)
        {
            services.AddSingleton<IHashCpfService, HashCpfService>();
            return services;
        }
    }
}
