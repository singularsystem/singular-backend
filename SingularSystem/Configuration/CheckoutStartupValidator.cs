using System;
using System.IO;
using Microsoft.Extensions.Configuration;

namespace SingularSystem.Configuration
{
    /// <summary>
    /// Validador fail-fast da configuração de checkout/webhook no boot (Req 2.5, 2.6).
    /// Integrado ao <see cref="ConfigValidator"/> do Módulo 1 e invocável isoladamente no Program.cs.
    /// Jamais registra o valor do segredo HMAC em logs ou mensagens de erro.
    /// </summary>
    public static class CheckoutStartupValidator
    {
        public const int FailureExitCode = 1;
        public const string WebhookTokenKey = "Checkout:Kiwify:WebhookToken";
        public const string KiwifyEnabledKey = "Checkout:Kiwify:Enabled";
        public const string GreennWebhookTokenKey = "Checkout:Greenn:WebhookToken";
        public const string GreennEnabledKey = "Checkout:Greenn:Enabled";
        public const string DefaultGatewayKey = "Checkout:DefaultGateway";
        public const string HmacAlgorithmKey = "Checkout:Kiwify:HmacAlgorithm";
        public const string RetryAttemptsKey = "Checkout:Retry:Attempts";
        public const string RetryDelaySecondsKey = "Checkout:Retry:DelaySeconds";
        public const string EmailRetryMaxAttemptsKey = "Checkout:EmailRetry:MaxAttempts";
        public const string EmailRetryInitialDelaySecondsKey = "Checkout:EmailRetry:InitialDelaySeconds";
        public const string AlertWindowSecondsKey = "Checkout:Alert:WindowSeconds";
        public const string TokenLifetimeHoursKey = "Checkout:TokenLifetimeHours";

        /// <summary>
        /// Adiciona os erros de validação de checkout ao <see cref="ConfigValidationResult"/> consolidado do Módulo 1.
        /// Exige o token de cada gateway somente quando ele está habilitado e falha quando ambos estão desligados (Req 8.10–8.12).
        /// </summary>
        public static void AppendErrors(IConfiguration configuration, ConfigValidationResult result)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentNullException.ThrowIfNull(result);

            var kiwifyEnabled = IsGatewayEnabled(configuration, KiwifyEnabledKey);
            var greennEnabled = IsGatewayEnabled(configuration, GreennEnabledKey);

            if (!kiwifyEnabled && !greennEnabled)
            {
                result.AddError(
                    "Checkout:Gateways",
                    "Ao menos um gateway de checkout (Checkout:Kiwify:Enabled ou Checkout:Greenn:Enabled) deve estar habilitado.");
            }

            if (kiwifyEnabled)
            {
                var kiwifyToken = configuration[WebhookTokenKey];
                if (string.IsNullOrWhiteSpace(kiwifyToken))
                {
                    result.AddError(WebhookTokenKey, "Variável ausente ou vazia.");
                }

                var algo = configuration[HmacAlgorithmKey];
                if (!string.IsNullOrWhiteSpace(algo) &&
                    !string.Equals(algo.Trim(), "SHA1", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(algo.Trim(), "SHA256", StringComparison.OrdinalIgnoreCase))
                {
                    result.AddError(HmacAlgorithmKey, "Algoritmo HMAC inválido. Os valores aceitos são 'SHA1' ou 'SHA256'.");
                }
            }

            if (greennEnabled)
            {
                var greennToken = configuration[GreennWebhookTokenKey];
                if (string.IsNullOrWhiteSpace(greennToken))
                {
                    result.AddError(GreennWebhookTokenKey, "Variável ausente ou vazia.");
                }
            }

            ValidateOptionalPositiveInt(configuration, RetryAttemptsKey, result);
            ValidateOptionalPositiveInt(configuration, RetryDelaySecondsKey, result);
            ValidateOptionalPositiveInt(configuration, EmailRetryMaxAttemptsKey, result);
            ValidateOptionalPositiveInt(configuration, EmailRetryInitialDelaySecondsKey, result);
            ValidateOptionalPositiveInt(configuration, AlertWindowSecondsKey, result);
            ValidateOptionalPositiveInt(configuration, TokenLifetimeHoursKey, result);
        }

        private static bool IsGatewayEnabled(IConfiguration configuration, string key)
        {
            var raw = configuration[key];
            if (string.IsNullOrWhiteSpace(raw))
            {
                return true;
            }

            return bool.TryParse(raw.Trim(), out var parsed) ? parsed : true;
        }

        public static bool TryValidate(IConfiguration configuration, out string? errorMessage)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            var result = new ConfigValidationResult();
            AppendErrors(configuration, result);

            if (result.IsValid)
            {
                errorMessage = null;
                return true;
            }

            errorMessage =
                $"[FATAL] Falha na validação de configuração do Checkout: " +
                string.Join("; ", result.ErrorMessages);
            return false;
        }

        public static bool Validate(IConfiguration configuration, TextWriter? errorWriter = null)
        {
            if (TryValidate(configuration, out var errorMessage))
            {
                return true;
            }

            (errorWriter ?? Console.Error).WriteLine(errorMessage);
            return false;
        }

        public static void ValidateOrExit(IConfiguration configuration)
        {
            if (!Validate(configuration, Console.Error))
            {
                Environment.Exit(FailureExitCode);
            }
        }

        private static void ValidateOptionalPositiveInt(
            IConfiguration configuration,
            string key,
            ConfigValidationResult result)
        {
            var raw = configuration[key];
            if (!string.IsNullOrWhiteSpace(raw) && (!int.TryParse(raw, out var value) || value <= 0))
            {
                result.AddError(key, "Deve ser um número inteiro positivo.");
            }
        }
    }
}
