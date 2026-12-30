using System;
using System.Globalization;
using System.Net;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Jobs;

namespace SingularSystem.Services
{
    public sealed record RenderedCheckoutEmail(string Subject, string HtmlBody);

    public interface ICheckoutEmailService
    {
        string BuildFirstAccessLink(string token, string email);
        string BuildPasswordResetLink(string token, string email);
        RenderedCheckoutEmail Render(CheckoutEmailDispatchRequest request);
    }

    /// <summary>
    /// Monta os 5 templates de e-mail transacional do Módulo 4 com identidade visual neutra da Singular System
    /// (<see cref="EmailLayout"/>), sem branding legado, utilizando remetente no domínio <c>singularsystem.com.br</c>
    /// (Req 5.1–5.5, 6.4, 6.6).
    /// </summary>
    public sealed class CheckoutEmailService : ICheckoutEmailService
    {
        private readonly CheckoutOptions _options;

        public CheckoutEmailService(IOptions<CheckoutOptions> options)
            : this(options?.Value ?? new CheckoutOptions())
        {
        }

        public CheckoutEmailService(CheckoutOptions options)
        {
            _options = options ?? new CheckoutOptions();
        }

        public string BuildFirstAccessLink(string token, string email)
        {
            var baseUrl = string.IsNullOrWhiteSpace(_options.FrontendUrl)
                ? "https://app.singularsystem.com.br"
                : _options.FrontendUrl.Trim().TrimEnd('/');

            return $"{baseUrl}/primeiro-acesso?token={Uri.EscapeDataString(token)}&email={Uri.EscapeDataString(email)}";
        }

        public string BuildPasswordResetLink(string token, string email)
        {
            var baseUrl = string.IsNullOrWhiteSpace(_options.FrontendUrl)
                ? "https://app.singularsystem.com.br"
                : _options.FrontendUrl.Trim().TrimEnd('/');

            return $"{baseUrl}/recuperar-senha/redefinir?token={Uri.EscapeDataString(token)}&email={Uri.EscapeDataString(email)}";
        }

        public RenderedCheckoutEmail Render(CheckoutEmailDispatchRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);

            return request.EmailType switch
            {
                CheckoutEmailType.Welcome => RenderWelcome(request, isResend: false),
                CheckoutEmailType.ResendFirstAccess => RenderWelcome(request, isResend: true),
                CheckoutEmailType.UpgradeConfirmation => RenderUpgrade(request),
                CheckoutEmailType.Suspension => RenderSuspension(request),
                CheckoutEmailType.Reactivation => RenderReactivation(request),
                CheckoutEmailType.PasswordReset => RenderPasswordReset(request),
                CheckoutEmailType.BlockedPurchaseSupportAlert => RenderBlockedPurchaseSupportAlert(request),
                CheckoutEmailType.BlockedPurchaseBuyerNotice => RenderBlockedPurchaseBuyerNotice(request),
                _ => throw new ArgumentOutOfRangeException(nameof(request.EmailType), request.EmailType, "Tipo de e-mail de checkout inválido.")
            };
        }

        private RenderedCheckoutEmail RenderWelcome(CheckoutEmailDispatchRequest request, bool isResend)
        {
            var lifetimeHours = Math.Max(1, _options.TokenLifetimeHours);
            var safeName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.RecipientName) ? "Profissional" : request.RecipientName.Trim());
            var safePlan = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.PlanName) ? "Singular" : request.PlanName.Trim());
            var link = BuildFirstAccessLink(request.FirstAccessToken ?? string.Empty, request.RecipientEmail);
            var safeLink = WebUtility.HtmlEncode(link);

            var subject = isResend
                ? "Singular System — Novo link de primeiro acesso"
                : "Bem-vindo(a) à Singular System — Defina sua senha de acesso";

            var heading = isResend
                ? "Novo link para definir sua senha"
                : $"Bem-vindo(a) à Singular System, {safeName}!";

            var intro = isResend
                ? "Você solicitou um novo link para definir sua senha de primeiro acesso na Singular System."
                : $"Sua assinatura do plano <strong>{safePlan}</strong> foi ativada com sucesso.";

            var innerHtml = $@"
<h2 style=""margin-top: 0; color: {EmailLayout.PrimaryColor};"">{heading}</h2>
<p>{intro}</p>
<p>Clique no botão abaixo para criar sua senha e acessar a plataforma:</p>
<p style=""text-align: center; margin: 28px 0;"">
    <a href=""{safeLink}"" style=""display: inline-block; background-color: {EmailLayout.AccentColor}; color: #ffffff; text-decoration: none; padding: 12px 24px; border-radius: 6px; font-weight: 600;"">Definir minha senha</a>
</p>
<p style=""font-size: 13px; color: #475569;""><strong>Importante:</strong> este link de primeiro acesso é de <strong>uso único</strong> e tem validade de <strong>{lifetimeHours} horas</strong>. Caso expire, você poderá solicitar um novo link na tela de acesso.</p>
<p style=""font-size: 12px; color: #64748b; word-break: break-all;"">Se o botão não funcionar, copie e cole este endereço no navegador:<br>{safeLink}</p>";

            return new RenderedCheckoutEmail(subject, EmailLayout.Wrap(subject, innerHtml));
        }

        private RenderedCheckoutEmail RenderUpgrade(CheckoutEmailDispatchRequest request)
        {
            var safeName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.RecipientName) ? "Profissional" : request.RecipientName.Trim());
            var safePlan = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.PlanName) ? "Singular" : request.PlanName.Trim());
            var activatedAt = (request.ActivatedAtUtc ?? DateTime.UtcNow).ToString("dd/MM/yyyy 'às' HH:mm 'UTC'", CultureInfo.InvariantCulture);
            var docsQuotaText = (request.QuotaDocuments ?? 0) == 0 ? "Ilimitado" : $"{request.QuotaDocuments} aluno(s)/documento(s)";
            var usersQuotaText = (request.MaxUsers ?? 0) == 0 ? "1 profissional titular (uso individual)" : $"Até {request.MaxUsers} usuário(s)/profissional(is)";

            const string subject = "Singular System — Confirmação de upgrade de plano";

            var innerHtml = $@"
<h2 style=""margin-top: 0; color: {EmailLayout.PrimaryColor};"">Upgrade de plano confirmado!</h2>
<p>Olá, {safeName}.</p>
<p>Sua assinatura na Singular System foi atualizada com sucesso. Confira os detalhes do seu novo plano:</p>
<ul style=""background-color: {EmailLayout.BackgroundColor}; padding: 16px 24px; border-radius: 6px;"">
    <li><strong>Novo plano:</strong> {safePlan}</li>
    <li><strong>Data de ativação:</strong> {activatedAt}</li>
    <li><strong>Cota de alunos/documentos:</strong> {docsQuotaText}</li>
    <li><strong>Limite de usuários/profissionais:</strong> {usersQuotaText}</li>
</ul>
<p>Os novos recursos já estão disponíveis na sua conta.</p>";

            return new RenderedCheckoutEmail(subject, EmailLayout.Wrap(subject, innerHtml));
        }

        private RenderedCheckoutEmail RenderSuspension(CheckoutEmailDispatchRequest request)
        {
            var safeName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.RecipientName) ? "Profissional" : request.RecipientName.Trim());
            var safeReason = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.SuspensionReason)
                ? "Estorno ou cancelamento registrado pelo gateway de pagamento."
                : request.SuspensionReason.Trim());
            var baseUrl = string.IsNullOrWhiteSpace(_options.FrontendUrl)
                ? "https://app.singularsystem.com.br"
                : _options.FrontendUrl.Trim().TrimEnd('/');

            const string subject = "Singular System — Aviso de suspensão de assinatura";

            var innerHtml = $@"
<h2 style=""margin-top: 0; color: {EmailLayout.PrimaryColor};"">Sua assinatura foi suspensa</h2>
<p>Olá, {safeName}.</p>
<p>Informamos que sua assinatura na Singular System foi transicionada para o estado <strong>Suspensa</strong>.</p>
<p><strong>Motivo:</strong> {safeReason}</p>
<p><strong>Preservação de dados:</strong> todos os seus alunos, documentos e configurações foram integralmente preservados. Enquanto suspensa, sua conta opera em modo somente-leitura.</p>
<p><strong>Como reativar:</strong> para restaurar o acesso completo imediatamente, basta realizar uma nova contratação de plano utilizando o mesmo e-mail cadastrado em <a href=""{WebUtility.HtmlEncode(baseUrl)}"">{WebUtility.HtmlEncode(baseUrl)}</a>.</p>";

            return new RenderedCheckoutEmail(subject, EmailLayout.Wrap(subject, innerHtml));
        }

        private RenderedCheckoutEmail RenderReactivation(CheckoutEmailDispatchRequest request)
        {
            var safeName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.RecipientName) ? "Profissional" : request.RecipientName.Trim());
            var safePlan = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.PlanName) ? "Singular" : request.PlanName.Trim());
            var activatedAt = (request.ActivatedAtUtc ?? DateTime.UtcNow).ToString("dd/MM/yyyy 'às' HH:mm 'UTC'", CultureInfo.InvariantCulture);

            const string subject = "Singular System — Assinatura reativada com sucesso";

            var innerHtml = $@"
<h2 style=""margin-top: 0; color: {EmailLayout.PrimaryColor};"">Bem-vindo(a) de volta! Sua assinatura foi reativada</h2>
<p>Olá, {safeName}.</p>
<p>Confirmamos o recebimento do seu pagamento e a reativação integral da sua conta na Singular System.</p>
<ul style=""background-color: {EmailLayout.BackgroundColor}; padding: 16px 24px; border-radius: 6px;"">
    <li><strong>Plano ativo:</strong> {safePlan}</li>
    <li><strong>Status:</strong> Ativo</li>
    <li><strong>Data de reativação:</strong> {activatedAt}</li>
</ul>
<p>Todos os seus dados preservados já estão novamente disponíveis para edição.</p>";

            return new RenderedCheckoutEmail(subject, EmailLayout.Wrap(subject, innerHtml));
        }

        private RenderedCheckoutEmail RenderPasswordReset(CheckoutEmailDispatchRequest request)
        {
            var lifetimeHours = Math.Max(1, _options.TokenLifetimeHours);
            var safeName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.RecipientName) ? "Profissional" : request.RecipientName.Trim());
            var link = BuildPasswordResetLink(request.FirstAccessToken ?? string.Empty, request.RecipientEmail);
            var safeLink = WebUtility.HtmlEncode(link);

            const string subject = "Singular System — Redefinição de senha";

            var innerHtml = $@"
<h2 style=""margin-top: 0; color: {EmailLayout.PrimaryColor};"">Solicitação de redefinição de senha</h2>
<p>Olá, {safeName}.</p>
<p>Recebemos uma solicitação para redefinir a senha da sua conta na Singular System.</p>
<p>Clique no botão abaixo para escolher uma nova senha:</p>
<p style=""text-align: center; margin: 28px 0;"">
    <a href=""{safeLink}"" style=""display: inline-block; background-color: {EmailLayout.AccentColor}; color: #ffffff; text-decoration: none; padding: 12px 24px; border-radius: 6px; font-weight: 600;"">Redefinir minha senha</a>
</p>
<p style=""font-size: 13px; color: #475569;""><strong>Importante:</strong> este link de redefinição é de <strong>uso único</strong> e tem validade de <strong>{lifetimeHours} horas</strong>. Se você não solicitou esta alteração, ignore este e-mail com segurança — sua senha atual permanecerá inalterada.</p>
<p style=""font-size: 12px; color: #64748b; word-break: break-all;"">Se o botão não funcionar, copie e cole este endereço no navegador:<br>{safeLink}</p>";

            return new RenderedCheckoutEmail(subject, EmailLayout.Wrap(subject, innerHtml));
        }

        private static RenderedCheckoutEmail RenderBlockedPurchaseSupportAlert(CheckoutEmailDispatchRequest request)
        {
            // Req 9.6–9.9, Property 18: contém APENAS ExternalOrderId, BlockedAtUtc e instrução por Gateway;
            // NUNCA inclui CPF, Hash_CPF, nome ou e-mail do comprador.
            var safeOrderId = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.ExternalOrderId) ? "desconhecido" : request.ExternalOrderId.Trim());
            var blockedUtc = request.ActivatedAtUtc.HasValue
                ? (request.ActivatedAtUtc.Value.Kind == DateTimeKind.Utc
                    ? request.ActivatedAtUtc.Value
                    : DateTime.SpecifyKind(request.ActivatedAtUtc.Value.ToUniversalTime(), DateTimeKind.Utc))
                : DateTime.UtcNow;
            var formattedUtc = blockedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

            var normalizedGateway = request.Gateway?.Trim() ?? string.Empty;
            string operationalInstruction;
            if (string.Equals(normalizedGateway, "Kiwify", StringComparison.OrdinalIgnoreCase))
            {
                operationalInstruction =
                    "acesse a Kiwify em <strong>Vendas → localizar pedido → reembolsar</strong> para devolver o valor ao comprador (ou utilize a liberação administrativa caso a compra deva ser provisionada).";
            }
            else if (string.Equals(normalizedGateway, "Greenn", StringComparison.OrdinalIgnoreCase))
            {
                operationalInstruction =
                    $"acesse a Greenn e localize a venda <strong>{safeOrderId}</strong> para reembolsá-la e devolver o valor ao comprador (ou utilize a liberação administrativa caso a compra deva ser provisionada).";
            }
            else
            {
                var safeGateway = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(normalizedGateway) ? "desconhecido" : normalizedGateway);
                operationalInstruction =
                    $"acesse o painel do gateway <strong>{safeGateway}</strong> e localize o pedido <strong>{safeOrderId}</strong> para reembolsá-lo (ou utilize a liberação administrativa caso a compra deva ser provisionada).";
            }

            var subject = $"Singular System — Compra bloqueada ({safeOrderId})";

            var innerHtml = $@"
<h2 style=""margin-top: 0; color: {EmailLayout.PrimaryColor};"">Compra bloqueada — ação necessária no gateway</h2>
<p>Uma compra nova foi bloqueada automaticamente pelo bloqueio de recompra e nenhuma conta foi provisionada.</p>
<ul style=""background-color: {EmailLayout.BackgroundColor}; padding: 16px 24px; border-radius: 6px;"">
    <li><strong>ExternalOrderId:</strong> {safeOrderId}</li>
    <li><strong>Data e hora do bloqueio (UTC):</strong> {formattedUtc}</li>
</ul>
<p><strong>Instrução operacional:</strong> {operationalInstruction}</p>";

            return new RenderedCheckoutEmail(subject, EmailLayout.Wrap(subject, innerHtml));
        }

        private static RenderedCheckoutEmail RenderBlockedPurchaseBuyerNotice(CheckoutEmailDispatchRequest request)
        {
            var safeName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.RecipientName) ? "Titular" : request.RecipientName.Trim());
            var safeOrderId = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.ExternalOrderId) ? "desconhecido" : request.ExternalOrderId.Trim());
            var safeReason = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(request.SuspensionReason)
                ? "Política automatizada de prevenção a fraudes e reembolsos recorrentes."
                : request.SuspensionReason.Trim());
            const string dpoEmail = "privacidade@singularsystem.com.br";

            var subject = $"Singular System — Aviso sobre revisão do pedido {safeOrderId}";

            var innerHtml = $@"
<h2 style=""margin-top: 0; color: {EmailLayout.PrimaryColor};"">Provisionamento automático retido para revisão humana</h2>
<p>Olá, {safeName}.</p>
<p>Informamos que a liberação automática do pedido <strong>{safeOrderId}</strong> foi temporariamente retida com base na nossa <strong>{safeReason}</strong>.</p>
<p>Em conformidade com o <strong>art. 20, §1º da LGPD (Lei nº 13.709/2018)</strong>, você tem direito a solicitar informações claras sobre os critérios adotados e a <strong>revisão humana</strong> desta decisão automatizada.</p>
<p>Para solicitar revisão ou reembolso, entre em contato com o nosso canal de Privacidade / DPO informando o código do pedido <strong>{safeOrderId}</strong>:</p>
<p style=""background-color: {EmailLayout.BackgroundColor}; padding: 12px 18px; border-radius: 6px;"">
    <strong>Canal de Revisão Humana e DPO:</strong> <a href=""mailto:{dpoEmail}?subject=Revisao%20LGPD%20Art%2020%20-%20{Uri.EscapeDataString(request.ExternalOrderId ?? string.Empty)}"">{dpoEmail}</a>
</p>";

            return new RenderedCheckoutEmail(subject, EmailLayout.Wrap(subject, innerHtml));
        }
    }
}
