using System;
using System.Threading.Tasks;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Text;
using SingularSystem.Configuration;
using SingularSystem.Interfaces;

namespace SingularSystem.Services;

/// <summary>
/// Implementação de <see cref="IEmailService"/> via MailKit com TLS/STARTTLS obrigatório.
/// Porta 25 sem TLS é rejeitada em produção (VULN-39).
/// </summary>
public class SmtpEmailService : IEmailService
{
    private readonly SmtpOptions _options;
    private readonly ILogger<SmtpEmailService> _logger;
    private readonly IHostEnvironment? _environment;

    public SmtpEmailService(
        IOptions<SmtpOptions> options,
        ILogger<SmtpEmailService> logger,
        IHostEnvironment? environment = null)
    {
        _options = options.Value;
        _logger = logger;
        _environment = environment;
    }

    internal SecureSocketOptions ResolveSocketOptions()
    {
        var isProduction = _environment?.IsProduction() ??
            string.Equals(
                Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
                Environments.Production,
                StringComparison.OrdinalIgnoreCase);

        if (_options.Port == 25)
        {
            if (isProduction)
            {
                throw new InvalidOperationException(
                    "Porta SMTP 25 sem TLS obrigatório não é permitida em produção. Utilize 587 (STARTTLS) ou 465 (TLS).");
            }

            return SecureSocketOptions.StartTlsWhenAvailable;
        }

        return _options.Port == 465
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTls;
    }

    public async Task SendEmailAsync(string to, string subject, string body, bool isHtml = true)
    {
        if (string.IsNullOrWhiteSpace(to))
            throw new ArgumentException("O destinatário do e-mail é obrigatório.", nameof(to));

        var socketOptions = ResolveSocketOptions();

        try
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress("Singular System", _options.FromAddress));
            message.To.Add(MailboxAddress.Parse(to));
            message.Subject = subject;
            message.Body = new TextPart(isHtml ? TextFormat.Html : TextFormat.Plain)
            {
                Text = body
            };

            using var client = new SmtpClient();
            await client.ConnectAsync(_options.Host, _options.Port, socketOptions);

            if (!string.IsNullOrWhiteSpace(_options.Username))
            {
                await client.AuthenticateAsync(_options.Username, _options.Password);
            }

            await client.SendAsync(message);
            await client.DisconnectAsync(quit: true);
            _logger.LogInformation("E-mail enviado com sucesso.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro no envio de e-mail.");
            throw;
        }
    }
}
