using System.Net;
using System.Net.Sockets;
using System.Text;
using Bonomi.BIM.Application.Monitoring;
using Bonomi.BIM.Domain.Alerts;
using Bonomi.BIM.Infrastructure.Monitoring;

namespace Bonomi.BIM.Api.Tests;

/// <summary>
/// SDD §31 (D60): o erro do canal de e-mail diz a etapa que falhou (conexão, autenticação ou envio), o servidor
/// e a última resposta SMTP, sem nunca mostrar a senha. Antes só aparecia "The SMTP server has unexpectedly disconnected."
/// </summary>
public sealed class SmtpSenderTests
{
    private const string Password = "SENHA-DE-APP-SECRETA";

    private static OutgoingNotification Message() =>
        new(NotificationEvent.Test, "[BIM] Teste", "Mensagem de teste", "{}");

    /// <summary>Servidor SMTP mínimo, sem TLS. <paramref name="onAuth"/> devolve a resposta ao AUTH; null fecha a conexão.</summary>
    private static (int Port, Task Server) StartFakeSmtp(Func<string?> onAuth, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var task = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync("220 fake.smtp ESMTP pronto");
                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                        await writer.WriteAsync("250-fake.smtp\r\n250-AUTH LOGIN PLAIN\r\n250 8BITMIME\r\n");
                    else if (line.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase))
                    {
                        var reply = onAuth();
                        if (reply is null) return; // derruba a conexão, como o Gmail faz com login bloqueado
                        await writer.WriteLineAsync(reply);
                        if (reply.StartsWith("4", StringComparison.Ordinal) && reply.Contains("closing", StringComparison.OrdinalIgnoreCase)) return;
                    }
                    else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase)) { await writer.WriteLineAsync("221 bye"); return; }
                    else await writer.WriteLineAsync("250 ok");
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (IOException) { }
            finally { listener.Stop(); }
        }, ct);
        return (port, task);
    }

    private static Dictionary<string, string> Settings(int port) => new()
    {
        ["host"] = "127.0.0.1", ["port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture), ["useTls"] = "false",
        ["user"] = "alertas@example.com", ["from"] = "alertas@example.com", ["to"] = "ops@example.com",
    };

    [Fact, Trait("Req", "RF128")]
    public async Task Disconnect_during_login_names_the_step_the_server_and_a_hint()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var (port, server) = StartFakeSmtp(() => null, cts.Token);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => new SmtpSender().SendAsync(Settings(port), Password, Message(), cts.Token));

        Assert.Contains("autenticação", ex.Message);
        Assert.Contains($"127.0.0.1:{port}", ex.Message);
        Assert.Contains("encerrou a conexão", ex.Message);
        Assert.Contains("senha de app", ex.Message);
        Assert.DoesNotContain(Password, ex.Message);
        await server;
    }

    [Fact, Trait("Req", "RF128")]
    public async Task Server_reply_before_closing_is_shown()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var (port, server) = StartFakeSmtp(() => "454 4.7.0 Too many login attempts, please try again later. closing", cts.Token);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => new SmtpSender().SendAsync(Settings(port), Password, Message(), cts.Token));

        Assert.Contains("autenticação", ex.Message);
        Assert.Contains("454 4.7.0 Too many login attempts", ex.Message);
        Assert.DoesNotContain(Password, ex.Message);
        await server;
    }

    [Fact, Trait("Req", "RF128")]
    public async Task Rejected_credentials_show_the_smtp_code()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var (port, server) = StartFakeSmtp(() => "535 5.7.8 Username and Password not accepted", cts.Token);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => new SmtpSender().SendAsync(Settings(port), Password, Message(), cts.Token));

        Assert.Contains("autenticação", ex.Message);
        Assert.Contains("535", ex.Message);
        Assert.Contains("Username and Password not accepted", ex.Message);
        Assert.DoesNotContain(Password, ex.Message);
        cts.Cancel();
        try { await server; } catch (OperationCanceledException) { }
    }

    [Fact, Trait("Req", "RF128")]
    public async Task Unreachable_server_names_the_connection_step()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // porta fechada

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => new SmtpSender().SendAsync(Settings(port), Password, Message(), default));

        Assert.Contains("conexão", ex.Message);
        Assert.Contains($"127.0.0.1:{port}", ex.Message);
    }
}
