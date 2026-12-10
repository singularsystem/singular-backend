namespace SingularSystem.Configuration
{
    /// <summary>
    /// Configurações centralizadas do módulo de Checkout, Webhooks e Provisionamento Automático
    /// (Módulo 4 — Req 1.9, 2.5, 2.7, 4.9, 5.4, 9.1, 9.5).
    /// A cifragem de payloads de auditoria utiliza ASP.NET Core DataProtection (Módulo 1), sem chave manual em env.
    /// </summary>
    public sealed class CheckoutOptions
    {
        public const string SectionName = "Checkout";

        public KiwifyCheckoutOptions Kiwify { get; set; } = new();
        public CheckoutRetryOptions Retry { get; set; } = new();
        public CheckoutEmailRetryOptions EmailRetry { get; set; } = new();
        public CheckoutAlertOptions Alert { get; set; } = new();

        /// <summary>
        /// Override JSON opcional de mapeamento productId -> plano (ex.: {"prod-1":"Standard"} ou array de objetos).
        /// </summary>
        public string? ProductPlanMap { get; set; }

        /// <summary>
        /// Validade em horas do token de primeiro acesso (default: 24h — Req 5.4).
        /// </summary>
        public int TokenLifetimeHours { get; set; } = 24;

        /// <summary>
        /// URL base do frontend para composição do link /primeiro-acesso (Req 5.1).
        /// </summary>
        public string FrontendUrl { get; set; } = "https://app.singularsystem.com.br";
    }

    public sealed class KiwifyCheckoutOptions
    {
        public const string SectionName = "Checkout:Kiwify";

        /// <summary>
        /// Token secreto do webhook Kiwify (obrigatório, validado fail-fast no startup — Req 2.5).
        /// </summary>
        public string WebhookToken { get; set; } = string.Empty;

        /// <summary>
        /// Nome do parâmetro de query que transporta a assinatura HMAC (default oficial Kiwify: "signature" — Req 2.7).
        /// </summary>
        public string SignatureParam { get; set; } = "signature";

        /// <summary>
        /// Algoritmo HMAC configurado para o adapter ("SHA1" default oficial Kiwify, ou "SHA256" — Req 2.7).
        /// </summary>
        public string HmacAlgorithm { get; set; } = "SHA1";
    }

    public sealed class CheckoutRetryOptions
    {
        public const string SectionName = "Checkout:Retry";

        /// <summary>
        /// Máximo de tentativas do job assíncrono de processamento (default: 3 — Req 1.9).
        /// </summary>
        public int Attempts { get; set; } = 3;

        /// <summary>
        /// Intervalo em segundos entre tentativas do job de processamento (default: 60s — Req 1.9).
        /// </summary>
        public int DelaySeconds { get; set; } = 60;
    }

    public sealed class CheckoutEmailRetryOptions
    {
        public const string SectionName = "Checkout:EmailRetry";

        /// <summary>
        /// Máximo de tentativas com Polly para envio de e-mail transacional (default: 5 — Req 9.1).
        /// </summary>
        public int MaxAttempts { get; set; } = 5;

        /// <summary>
        /// Intervalo inicial em segundos (dobra a cada tentativa: 30s, 60s, 120s, 240s, 480s — Req 9.1).
        /// </summary>
        public int InitialDelaySeconds { get; set; } = 30;

        /// <summary>
        /// Intervalo máximo de espera em segundos (default: 480s — Req 9.1).
        /// </summary>
        public int MaxDelaySeconds { get; set; } = 480;
    }

    public sealed class CheckoutAlertOptions
    {
        public const string SectionName = "Checkout:Alert";

        /// <summary>
        /// Janela em segundos para disparo do alerta interno após falha terminante de provisionamento (default: 60s — Req 9.5).
        /// </summary>
        public int WindowSeconds { get; set; } = 60;
    }
}
