using System.Text.Json;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Bonomi.BIM.Application.Monitoring;
using Bonomi.BIM.Domain.Alerts;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.DataProtection;
using MimeKit;

namespace Bonomi.BIM.Infrastructure.Monitoring;

/// <summary>Webhook (RF131): POST JSON com assinatura HMAC-SHA256 do corpo em X-BIM-Signature.</summary>
public sealed class WebhookSender(HttpClient http) : INotificationSender
{
    public NotificationChannelKind Kind => NotificationChannelKind.Webhook;

    public static string Sign(string secret, string body)
        => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    public async Task SendAsync(IReadOnlyDictionary<string, string> settings, string? secret, OutgoingNotification message, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, settings["url"])
        {
            Content = new StringContent(message.Payload, Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("X-BIM-Event", message.Event.ToString().ToLowerInvariant());
        if (!string.IsNullOrEmpty(secret)) req.Headers.Add("X-BIM-Signature", Sign(secret, message.Payload));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var res = await http.SendAsync(req, timeout.Token);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"Webhook respondeu HTTP {(int)res.StatusCode}.");
    }
}

/// <summary>Telegram (RF130): sendMessage do Bot API. apiBaseUrl só para testes.</summary>
public sealed class TelegramSender(HttpClient http) : INotificationSender
{
    public NotificationChannelKind Kind => NotificationChannelKind.Telegram;

    public async Task SendAsync(IReadOnlyDictionary<string, string> settings, string? secret, OutgoingNotification message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(secret)) throw new InvalidOperationException("Token do bot não configurado.");
        var baseUrl = settings.TryGetValue("apiBaseUrl", out var b) ? b.TrimEnd('/') : "https://api.telegram.org";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var res = await http.PostAsJsonAsync($"{baseUrl}/bot{secret}/sendMessage",
            new { chat_id = settings["chatId"], text = $"{message.Subject}\n\n{message.Body}", disable_web_page_preview = true }, timeout.Token);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            // Nunca propagar a URL (ela contém o token).
            throw new HttpRequestException($"Telegram respondeu HTTP {(int)res.StatusCode}: {(body.Length > 300 ? body[..300] : body)}");
        }
    }
}

/// <summary>
/// WhatsApp (RF129) pela Evolution API v2 (SDD §27, D38–D41): POST {baseUrl}/message/sendText/{instance} com o cabeçalho
/// apikey, uma chamada por destino.
/// </summary>
public sealed class WhatsAppSender(HttpClient http) : INotificationSender
{
    public NotificationChannelKind Kind => NotificationChannelKind.WhatsApp;

    public static string Text(OutgoingNotification m) => $"*{m.Subject}*\n\n{m.Body}";

    public async Task SendAsync(IReadOnlyDictionary<string, string> settings, string? secret, OutgoingNotification message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(secret)) throw new InvalidOperationException("Chave da Evolution API não configurada.");
        var url = $"{settings["baseUrl"].TrimEnd('/')}/message/sendText/{Uri.EscapeDataString(settings["instance"])}";
        foreach (var number in NotificationChannel.WhatsAppRecipients(settings["to"]))
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) 
            {
                // Corpo bufferizado (Content-Length), não "chunked" como o JsonContent.Create.
                Content = new StringContent(JsonSerializer.Serialize(new { number, text = Text(message) }), Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("apikey", secret);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var res = await http.SendAsync(req, timeout.Token);
            if (!res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync(ct);
                body = body.Replace(secret, "***", StringComparison.Ordinal);
                throw new HttpRequestException($"Evolution API respondeu HTTP {(int)res.StatusCode} para {number}: {(body.Length > 300 ? body[..300] : body)}");
            }
        }
    }
}

/// <summary>E-mail (RF128) via SMTP com STARTTLS ou TLS implícito (porta 465).</summary>
public sealed class SmtpSender : INotificationSender
{
    public NotificationChannelKind Kind => NotificationChannelKind.Email;

    public async Task SendAsync(IReadOnlyDictionary<string, string> settings, string? secret, OutgoingNotification message, CancellationToken ct)
    {
        var mail = new MimeMessage();
        mail.From.Add(MailboxAddress.Parse(settings["from"]));
        foreach (var to in settings["to"].Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            mail.To.Add(MailboxAddress.Parse(to));
        mail.Subject = message.Subject;
        mail.Body = new TextPart("plain") { Text = message.Body };

        var host = settings["host"];
        var port = int.Parse(settings["port"], System.Globalization.CultureInfo.InvariantCulture);
        var useTls = !settings.TryGetValue("useTls", out var t) || !string.Equals(t, "false", StringComparison.OrdinalIgnoreCase);
        var security = !useTls ? SecureSocketOptions.None : port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        // SDD §31 (D60): guarda a conversa SMTP (com AUTH mascarado) para dizer no erro a etapa e a última resposta do servidor.
        using var log = new MemoryStream();
        using var client = new SmtpClient(new ProtocolLogger(log, leaveOpen: true) { RedactSecrets = true }) { Timeout = 20_000 };
        var step = "conexão";
        try
        {
            await client.ConnectAsync(host, port, security, ct);
            if (settings.TryGetValue("user", out var user) && !string.IsNullOrEmpty(user))
            {
                step = "autenticação";
                await client.AuthenticateAsync(user, secret ?? "", ct);
            }
            step = "envio";
            await client.SendAsync(new MailKit.SendRequest(mail), ct);
            await client.DisconnectAsync(true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new SmtpDeliveryException(Describe(step, host, port, ex, LastServerReply(log), secret), ex);
        }
    }

    internal static string Describe(string step, string host, int port, Exception ex, string? lastReply, string? secret)
    {
        var text = new StringBuilder($"Falha na {step} com {host}:{port}: {ex.Message}");
        if (lastReply is not null && !ex.Message.Contains(lastReply, StringComparison.Ordinal)) text.Append($" Última resposta do servidor: \"{lastReply}\".");
        if (ex is SmtpProtocolException or ServiceNotConnectedException or IOException && step == "autenticação")
            text.Append(" O servidor encerrou a conexão durante a autenticação. No Gmail/Google Workspace isso costuma ser login bloqueado "
                + "para um IP novo (confira os alertas em myaccount.google.com/notifications) ou senha de app inválida.");
        var message = text.ToString();
        return string.IsNullOrEmpty(secret) ? message : message.Replace(secret, "***", StringComparison.Ordinal);
    }

    /// <summary>Última linha que o servidor mandou (o ProtocolLogger prefixa com "S: ").</summary>
    internal static string? LastServerReply(MemoryStream log)
    {
        var lines = Encoding.UTF8.GetString(log.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var last = lines.LastOrDefault(l => l.StartsWith("S: ", StringComparison.Ordinal));
        return last?[3..];
    }
}

/// <summary>Erro de envio de e-mail com a etapa, o servidor e a última resposta SMTP (nunca a senha).</summary>
public sealed class SmtpDeliveryException(string message, Exception inner) : Exception(message, inner);

public sealed class DataProtectionSecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("Bonomi.BIM.NotificationSecrets.v1");
    public string Protect(string plain) => _protector.Protect(plain);
    public string Unprotect(string protectedValue) => _protector.Unprotect(protectedValue);
}
