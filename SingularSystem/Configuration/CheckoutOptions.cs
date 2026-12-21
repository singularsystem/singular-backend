using System;
using System.Collections.Generic;

namespace SingularSystem.Configuration
{
    /// <summary>
    /// Configurações centralizadas do módulo de Checkout, Webhooks, Provisionamento Automático
    /// e defesas antiabuso da garantia de 7 dias (Módulo 4 + garantia-7-dias-antiabuso).
    /// A cifragem de payloads de auditoria utiliza ASP.NET Core DataProtection (Módulo 1), sem chave manual em env.
    /// </summary>
    public sealed class CheckoutOptions
    {
        public const string SectionName = "Checkout";

        public static readonly string[] DefaultCommonEmailDomains =
        {
            "gmail.com",
            "hotmail.com",
            "outlook.com",
            "yahoo.com",
            "yahoo.com.br",
            "icloud.com",
            "live.com",
            "uol.com.br",
            "bol.com.br",
            "terra.com.br"
        };

        public const string DefaultSupportEmail = "singularsystemm@gmail.com";

        public KiwifyCheckoutOptions Kiwify { get; set; } = new();
        public GreennCheckoutOptions Greenn { get; set; } = new();
        public CheckoutRetryOptions Retry { get; set; } = new();
        public CheckoutEmailRetryOptions EmailRetry { get; set; } = new();
        public CheckoutAlertOptions Alert { get; set; } = new();

        // Garantia 7 dias e defesas antiabuso (Task 1.1)
        public CheckoutQuotaOptions Quota { get; set; } = new();
        public CheckoutChargebackOptions Chargeback { get; set; } = new();
        public CheckoutSupportAlertRetryOptions SupportAlertRetry { get; set; } = new();
        public CheckoutRetentionOptions Retention { get; set; } = new();

        /// <summary>
        /// Chave secreta HMAC-SHA256 exclusiva para cálculo do Hash_CPF (Req 3.10, 3.11).
        /// NÃO rotacionar sem migração formal — trocar a chave invalida todos os hashes já gravados.
        /// </summary>
        public string? HashCpfSecret { get; set; }

        /// <summary>
        /// Domínios de e-mail comuns ignorados no alerta de reembolso em série por domínio (Req 5.10).
        /// </summary>
        public List<string> CommonEmailDomains { get; set; } = new(DefaultCommonEmailDomains);

        /// <summary>
        /// Endereço de e-mail do suporte que recebe avisos de compra bloqueada (Req 14.2).
        /// </summary>
        public string SupportEmail { get; set; } = DefaultSupportEmail;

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

        /// <summary>
        /// Gateway padrão usado em fluxos sem gateway no contexto (ex.: reenvio de primeiro acesso,
        /// redefinição de senha e entradas de ProductPlanMap sem campo gateway).
        /// Deve ser alterado para "Greenn" no mesmo deploy em que a Kiwify for desligada (Req 8.5, 9.1–9.3).
        /// </summary>
        public string DefaultGateway { get; set; } = "Kiwify";

        public IReadOnlyCollection<string> GetEffectiveCommonEmailDomains() =>
            CommonEmailDomains is { Count: > 0 } ? CommonEmailDomains : DefaultCommonEmailDomains;

        public string GetEffectiveSupportEmail() =>
            string.IsNullOrWhiteSpace(SupportEmail) ? DefaultSupportEmail : SupportEmail.Trim();

        public string GetEffectiveDefaultGateway() =>
            string.IsNullOrWhiteSpace(DefaultGateway) ? "Kiwify" : DefaultGateway.Trim();
    }

    public sealed class CheckoutQuotaOptions
    {
        public const string SectionName = "Checkout:Quota";

        /// <summary>
        /// Prazo de expiração em minutos de uma reserva sem desfecho (padrão 5, mínimo 1 — Req 1.22).
        /// </summary>
        public int ReservationTtlMinutes { get; set; } = 5;

        public TimeSpan GetEffectiveReservationTtl() =>
            TimeSpan.FromMinutes(Math.Max(1, ReservationTtlMinutes));
    }

    public sealed class CheckoutChargebackOptions
    {
        public const string SectionName = "Checkout:Chargeback";

        /// <summary>
        /// Controla se chargeback grava RefundRecord e conta no Bloqueio_Recompra (padrão true — Req 4.10).
        /// Lido via IOptionsMonitor para valer sem reinício.
        /// </summary>
        public bool CountsForBlock { get; set; } = true;
    }

    public sealed class CheckoutSupportAlertRetryOptions
    {
        public const string SectionName = "Checkout:SupportAlertRetry";

        /// <summary>
        /// Máximo de tentativas para o Aviso_Suporte de compra bloqueada (padrão 5 — Req 14.5).
        /// </summary>
        public int Attempts { get; set; } = 5;

        public int GetEffectiveAttempts() => Math.Max(1, Attempts);
    }

    public sealed class CheckoutRetentionOptions
    {
        public const string SectionName = "Checkout:Retention";

        /// <summary>
        /// Retenção máxima em meses corridos (padrão 12 — Req 13.1–13.3).
        /// </summary>
        public int MonthsToExpire { get; set; } = 12;

        /// <summary>
        /// Tamanho do lote por tipo na Rotina_Limpeza (padrão 200 — Req 13.10).
        /// </summary>
        public int BatchSize { get; set; } = 200;

        /// <summary>
        /// Limite de lotes por tipo por execução (padrão 50 — proteção contra loops infinitos).
        /// </summary>
        public int MaxBatchesPerRun { get; set; } = 50;

        public int GetEffectiveMonthsToExpire() => Math.Max(1, MonthsToExpire);
        public int GetEffectiveBatchSize() => Math.Max(1, BatchSize);
        public int GetEffectiveMaxBatchesPerRun() => Math.Max(1, MaxBatchesPerRun);
    }

    public sealed class KiwifyCheckoutOptions
    {
        public const string SectionName = "Checkout:Kiwify";

        /// <summary>
        /// Habilita ou desabilita a rota de webhook da Kiwify (padrão true — Req 5.7).
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Token secreto do webhook Kiwify (obrigatório quando Enabled=true, validado fail-fast no startup — Req 2.5, 8.10).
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

    public sealed class GreennCheckoutOptions
    {
        public const string SectionName = "Checkout:Greenn";

        /// <summary>
        /// Habilita ou desabilita a rota de webhook da Greenn (padrão true — Req 5.8).
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Token estático enviado pela Greenn no header X-Webhook-Token (obrigatório quando Enabled=true — Req 8.1, 8.2, 8.10).
        /// </summary>
        public string WebhookToken { get; set; } = string.Empty;

        /// <summary>
        /// Token opcional de API da Greenn (reservado; não usado nesta feature — Req 6.6, 8.1).
        /// </summary>
        public string? ApiToken { get; set; }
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
