using System.Net.Sockets;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Alarms;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace CodeControl.Alarms;

/// <summary>Resultado de um envio. <see cref="Transient"/> = vale tentar de novo mais tarde (rede, servidor ocupado).</summary>
public sealed record DeliveryResult(bool Success, bool Transient, string? Error)
{
    public static DeliveryResult Ok { get; } = new(true, false, null);
}

/// <summary>
/// Canal de notificação. Hoje só e-mail; Telegram, webhooks, WhatsApp Business e Teams (seção 23) entram como novos
/// canais sem mudar o motor de alarmes nem a fila: cada item da fila guarda o nome do canal.
/// </summary>
public interface INotificationChannel
{
    string Name { get; }

    Task<DeliveryResult> SendAsync(IReadOnlyList<string> recipients, string subject, string body, string? attachmentPath, CancellationToken ct);
}

/// <summary>Lê as configurações SMTP salvas (senha protegida por DPAPI e aberta só na hora de enviar).</summary>
public sealed class SmtpSettingsProvider(ISettingsRepository settings)
{
    public async Task<SmtpSettings> GetAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SmtpSettings.SettingsKey, ct).ConfigureAwait(false) is { Length: > 0 } json
            ? System.Text.Json.JsonSerializer.Deserialize<SmtpSettings>(json, SmtpJson.Options) ?? new SmtpSettings()
            : new SmtpSettings();
}

public static class SmtpJson
{
    public static System.Text.Json.JsonSerializerOptions Options { get; } = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
}

/// <summary>E-mail por SMTP com MailKit (TLS, STARTTLS ou sem criptografia, autenticação opcional).</summary>
public sealed class EmailChannel(SmtpSettingsProvider settings, ISecretProtector secrets) : INotificationChannel
{
    public const string ChannelName = "E-mail";

    /// <summary>Anexo maior que isso vai só como caminho no texto (servidores costumam recusar acima de 10–25 MB).</summary>
    public const long MaxAttachmentBytes = 15L * 1024 * 1024;

    public string Name => ChannelName;

    public async Task<DeliveryResult> SendAsync(IReadOnlyList<string> recipients, string subject, string body, string? attachmentPath, CancellationToken ct)
    {
        var smtp = await settings.GetAsync(ct).ConfigureAwait(false);
        if (!smtp.Enabled)
        {
            // Fica pendente: quando o SMTP for configurado, a fila sai sozinha (nada é descartado em silêncio).
            return new DeliveryResult(false, true, "O envio de e-mail está desativado nas configurações de notificação.");
        }

        if (smtp.Validate().FirstOrDefault() is { } invalid)
        {
            return new DeliveryResult(false, true, "Configuração SMTP incompleta: " + invalid.Message);
        }

        string? password = null;
        if (!string.IsNullOrEmpty(smtp.ProtectedPassword))
        {
            try
            {
                password = secrets.Unprotect(smtp.ProtectedPassword);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return new DeliveryResult(false, false, "A senha SMTP salva não pode ser aberta neste computador. Informe a senha de novo nas configurações.");
            }
        }

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(MessageTemplate.SingleLine(smtp.FromName ?? string.Empty), smtp.FromAddress));
        foreach (var r in recipients)
        {
            message.To.Add(MailboxAddress.Parse(r));
        }

        message.Subject = MessageTemplate.SingleLine(subject);
        var builder = new BodyBuilder { TextBody = body };
        if (attachmentPath is not null)
        {
            var file = new FileInfo(attachmentPath);
            if (!file.Exists)
            {
                builder.TextBody += $"\n\n(O arquivo anexo {file.Name} não existe mais no servidor.)";
            }
            else if (file.Length > MaxAttachmentBytes)
            {
                builder.TextBody += $"\n\n(O arquivo {file.Name} tem {file.Length / 1048576.0:0.0} MB, acima do limite de anexo; está em {file.FullName}.)";
            }
            else
            {
                builder.Attachments.Add(file.FullName, ct);
            }
        }

        message.Body = builder.ToMessageBody();

        using var client = new SmtpClient { Timeout = smtp.TimeoutSeconds * 1000 };
        try
        {
            var options = smtp.Security switch
            {
                SmtpSecurity.Tls => SecureSocketOptions.SslOnConnect,
                SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
                SmtpSecurity.None => SecureSocketOptions.None,
                _ => SecureSocketOptions.StartTlsWhenAvailable,
            };
            await client.ConnectAsync(smtp.Host, smtp.Port, options, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(smtp.User))
            {
                await client.AuthenticateAsync(smtp.User, password ?? string.Empty, ct).ConfigureAwait(false);
            }

            await client.SendAsync(message, ct).ConfigureAwait(false);
            await client.DisconnectAsync(true, ct).ConfigureAwait(false);
            return DeliveryResult.Ok;
        }
        catch (AuthenticationException ex)
        {
            return new DeliveryResult(false, false, "Usuário ou senha SMTP recusados pelo servidor: " + ex.Message);
        }
        catch (SmtpCommandException ex)
        {
            return new DeliveryResult(false, ex.IsTransient, $"O servidor SMTP recusou o envio ({(int)ex.StatusCode}): {ex.Message}");
        }
        catch (SslHandshakeException ex)
        {
            return new DeliveryResult(false, false, "Falha no TLS com o servidor SMTP (confira a porta e o tipo de segurança): " + ex.Message);
        }
        catch (Exception ex) when (ex is SocketException or IOException or TimeoutException or SmtpProtocolException or ServiceNotConnectedException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return new DeliveryResult(false, true, "Sem conexão com o servidor SMTP: " + ex.Message);
        }
    }
}
