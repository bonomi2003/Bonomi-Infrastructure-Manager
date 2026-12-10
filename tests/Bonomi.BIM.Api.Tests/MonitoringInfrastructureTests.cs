using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Monitoring;
using Bonomi.BIM.Domain.Alerts;
using Bonomi.BIM.Domain.Applications;
using Bonomi.BIM.Infrastructure.Monitoring;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Servidor HTTP local (Kestrel) que faz o papel de aplicação monitorada, receptor de webhook e Bot API do Telegram.</summary>
public sealed class FakeTargetServer : IAsyncLifetime
{
    private WebApplication? _app;
    public string HttpUrl { get; private set; } = "";
    public string HttpsUrl { get; private set; } = "";
    public X509Certificate2 Certificate { get; } = CreateSelfSigned();
    public List<(string Path, Dictionary<string, string> Headers, string Body)> Received { get; } = [];

    private static X509Certificate2 CreateSelfSigned()
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        var notAfter = DateTimeOffset.UtcNow.AddDays(20).Date;
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), notAfter);
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0);
            k.Listen(IPAddress.Loopback, 0, o => o.UseHttps(Certificate));
        });
        _app = builder.Build();
        _app.MapGet("/health/live", () => Results.Ok("ok"));
        _app.MapGet("/health/ready", () => Results.StatusCode(503));
        _app.MapGet("/health/slow", async () => { await Task.Delay(3000); return Results.Ok(); });
        _app.MapGet("/health/dependencies", (HttpRequest r) =>
            r.Headers.Authorization == "Bearer s3cret" ? Results.Ok() : Results.StatusCode(401));
        _app.MapPost("/{**path}", async (HttpRequest r) =>
        {
            using var reader = new StreamReader(r.Body);
            var body = await reader.ReadToEndAsync();
            var headers = r.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            lock (Received) Received.Add((r.Path.Value!, headers, body));
            return r.Path.Value!.Contains("fail") ? Results.StatusCode(500) : Results.Ok(new { ok = true });
        });
        await _app.StartAsync();
        var addresses = _app.Urls.ToList();
        HttpUrl = addresses.First(a => a.StartsWith("http://"));
        HttpsUrl = addresses.First(a => a.StartsWith("https://")).Replace("127.0.0.1", "localhost");
    }

    public async Task DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}

public sealed class MonitoringInfrastructureTests(FakeTargetServer server) : IClassFixture<FakeTargetServer>
{
    private sealed class Clock : IClock { public DateTimeOffset UtcNow => DateTimeOffset.UtcNow; }

    private static HealthEndpoint Endpoint(string url, int expected = 200, int timeoutMs = 2000, string? auth = null)
    {
        var app = MonitoredApplication.Create("ERP", Guid.NewGuid(), null, null, [], DateTimeOffset.UtcNow);
        app.SetEndpoints([new HealthEndpointSpec(EndpointKind.Live, url, expected, timeoutMs, 1000, 15, auth)], DateTimeOffset.UtcNow);
        return app.Endpoints[0];
    }

    [Fact]
    public async Task Probe_reports_up_with_status_and_duration()
    {
        using var probe = new HttpHealthProbe(new Clock());
        var r = await probe.CheckAsync(Endpoint($"{server.HttpUrl}/health/live"), CancellationToken.None);
        Assert.True(r.Up);
        Assert.Equal(200, r.StatusCode);
        Assert.Null(r.Error);
        Assert.Null(r.CertificateExpiresAt);
    }

    [Fact]
    public async Task Probe_reports_unexpected_status_as_down()
    {
        using var probe = new HttpHealthProbe(new Clock());
        var r = await probe.CheckAsync(Endpoint($"{server.HttpUrl}/health/ready"), CancellationToken.None);
        Assert.False(r.Up);
        Assert.Equal(503, r.StatusCode);
        Assert.Contains("503", r.Error);
    }

    [Fact]
    public async Task Probe_times_out()
    {
        using var probe = new HttpHealthProbe(new Clock());
        var r = await probe.CheckAsync(Endpoint($"{server.HttpUrl}/health/slow", timeoutMs: 500), CancellationToken.None);
        Assert.False(r.Up);
        Assert.Null(r.StatusCode);
        Assert.Contains("500 ms", r.Error);
        Assert.InRange(r.DurationMs, 400, 2500);
    }

    [Fact]
    public async Task Probe_sends_auth_header()
    {
        using var probe = new HttpHealthProbe(new Clock());
        Assert.False((await probe.CheckAsync(Endpoint($"{server.HttpUrl}/health/dependencies"), default)).Up);
        Assert.True((await probe.CheckAsync(Endpoint($"{server.HttpUrl}/health/dependencies", auth: "Authorization: Bearer s3cret"), default)).Up);
    }

    [Fact]
    public async Task Probe_connection_refused_is_down()
    {
        using var probe = new HttpHealthProbe(new Clock());
        var r = await probe.CheckAsync(Endpoint("http://127.0.0.1:1/health/live"), default);
        Assert.False(r.Up);
        Assert.False(string.IsNullOrEmpty(r.Error));
    }

    [Fact]
    public async Task Probe_treats_untrusted_certificate_as_failure_but_reads_expiry()
    {
        using var probe = new HttpHealthProbe(new Clock());
        var r = await probe.CheckAsync(Endpoint($"{server.HttpsUrl}/health/live"), default);
        Assert.False(r.Up);
        Assert.Contains("Certificado inválido", r.Error);
        Assert.Equal(server.Certificate.NotAfter.ToUniversalTime(), r.CertificateExpiresAt!.Value.UtcDateTime);
    }

    [Fact]
    public async Task Probe_accepting_invalid_certificates_reads_expiry_on_success()
    {
        using var probe = new HttpHealthProbe(new Clock(), acceptInvalidCertificates: true);
        var r = await probe.CheckAsync(Endpoint($"{server.HttpsUrl}/health/live"), default);
        Assert.True(r.Up);
        Assert.Equal(server.Certificate.NotAfter.ToUniversalTime(), r.CertificateExpiresAt!.Value.UtcDateTime);
    }

    private static OutgoingNotification Message() =>
        new(NotificationEvent.Opened, "[BIM] INC-0001 aberto", "CPU alta em SQL-01", "{\"incident\":\"INC-0001\"}");

    [Fact]
    public async Task Webhook_posts_payload_with_hmac_signature()
    {
        using var http = new HttpClient();
        var sender = new WebhookSender(http);
        await sender.SendAsync(new Dictionary<string, string> { ["url"] = $"{server.HttpUrl}/hook" }, "segredo", Message(), default);
        var got = server.Received.Last(r => r.Path == "/hook");
        Assert.Equal("{\"incident\":\"INC-0001\"}", got.Body);
        var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData("segredo"u8, Encoding.UTF8.GetBytes(got.Body)));
        Assert.Equal(expected, got.Headers["X-BIM-Signature"]);
        Assert.Equal("opened", got.Headers["X-BIM-Event"]);
    }

    [Fact]
    public async Task Webhook_error_status_throws()
    {
        using var http = new HttpClient();
        var sender = new WebhookSender(http);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            sender.SendAsync(new Dictionary<string, string> { ["url"] = $"{server.HttpUrl}/hook-fail" }, null, Message(), default));
    }

    [Fact]
    public async Task Telegram_calls_send_message_with_chat_id()
    {
        using var http = new HttpClient();
        var sender = new TelegramSender(http);
        await sender.SendAsync(new Dictionary<string, string> { ["chatId"] = "-1001", ["apiBaseUrl"] = server.HttpUrl }, "123:ABC", Message(), default);
        var got = server.Received.Last(r => r.Path == "/bot123:ABC/sendMessage");
        using var doc = JsonDocument.Parse(got.Body);
        Assert.Equal("-1001", doc.RootElement.GetProperty("chat_id").GetString());
        Assert.Contains("CPU alta em SQL-01", doc.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Telegram_error_does_not_leak_token()
    {
        using var http = new HttpClient();
        var sender = new TelegramSender(http);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => sender.SendAsync(
            new Dictionary<string, string> { ["chatId"] = "1", ["apiBaseUrl"] = $"{server.HttpUrl}/fail" }, "999:SECRET", Message(), default));
        Assert.DoesNotContain("SECRET", ex.Message);
    }

    [Fact, Trait("Req", "RF129")]
    public async Task WhatsApp_posts_send_text_to_the_evolution_api_for_each_recipient()
    {
        using var http = new HttpClient();
        var sender = new WhatsAppSender(http);
        Assert.Equal(Bonomi.BIM.Domain.Alerts.NotificationChannelKind.WhatsApp, sender.Kind);

        await sender.SendAsync(new Dictionary<string, string>
        {
            ["baseUrl"] = server.HttpUrl + "/", ["instance"] = "bonomi alertas", ["to"] = "5511999998888, 120363025246125486@g.us",
        }, "chave-evo", Message(), default);

        var got = server.Received.Where(r => r.Path == "/message/sendText/bonomi alertas").ToList();
        Assert.Equal(2, got.Count);
        Assert.All(got, r => Assert.Equal("chave-evo", r.Headers["apikey"]));
        // Corpo com Content-Length (não "chunked"): servidores simples e alguns proxies na frente da Evolution leem corpo vazio.
        Assert.All(got, r => Assert.Equal(Encoding.UTF8.GetByteCount(r.Body).ToString(), r.Headers.GetValueOrDefault("Content-Length")));
        var bodies = got.Select(r => JsonDocument.Parse(r.Body).RootElement).ToList();
        Assert.Equal(["5511999998888", "120363025246125486@g.us"], bodies.Select(b => b.GetProperty("number").GetString()));
        Assert.All(bodies, b => Assert.StartsWith("*", b.GetProperty("text").GetString()));
        Assert.All(bodies, b => Assert.Contains("CPU alta em SQL-01", b.GetProperty("text").GetString()));
    }

    [Fact, Trait("Req", "RF129")]
    public async Task WhatsApp_error_names_the_status_but_not_the_key()
    {
        using var http = new HttpClient();
        var sender = new WhatsAppSender(http);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => sender.SendAsync(new Dictionary<string, string>
        {
            ["baseUrl"] = server.HttpUrl + "/fail", ["instance"] = "bonomi", ["to"] = "5511999998888",
        }, "CHAVE-SECRETA", Message(), default));
        Assert.Contains("500", ex.Message);
        Assert.DoesNotContain("CHAVE-SECRETA", ex.Message);
    }

    [Fact]
    public void Secret_protector_round_trips_and_hides_plaintext()
    {
        var provider = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("bim-tests");
        var p = new DataProtectionSecretProtector(provider);
        var enc = p.Protect("token-123");
        Assert.DoesNotContain("token-123", enc);
        Assert.Equal("token-123", p.Unprotect(enc));
    }

    [Theory]
    [InlineData("169.254.169.254", true, true)]
    [InlineData("100.100.100.200", true, true)]
    [InlineData("0.0.0.0", true, true)]
    [InlineData("224.0.0.1", true, true)]
    [InlineData("fe80::1", true, true)]
    [InlineData("::ffff:169.254.169.254", true, true)]
    [InlineData("127.0.0.1", true, false)]
    [InlineData("127.0.0.1", false, true)]
    [InlineData("10.1.2.3", false, true)]
    [InlineData("192.168.0.10", false, true)]
    [InlineData("10.1.2.3", true, false)]
    [InlineData("8.8.8.8", false, false)]
    public void Outbound_guard_blocks_metadata_and_optionally_private_targets(string ip, bool allowPrivate, bool blocked)
        => Assert.Equal(blocked, OutboundGuard.IsBlocked(System.Net.IPAddress.Parse(ip), allowPrivate));

    [Fact]
    public async Task Probe_refuses_cloud_metadata_endpoint()
    {
        using var probe = new HttpHealthProbe(new Clock());
        var r = await probe.CheckAsync(Endpoint("http://169.254.169.254/latest/meta-data/"), default);
        Assert.False(r.Up);
        Assert.Contains("bloqueado", r.Error);
    }

    [Fact]
    public async Task Probe_without_private_targets_refuses_loopback()
    {
        using var probe = new HttpHealthProbe(new Clock(), allowPrivateTargets: false);
        var r = await probe.CheckAsync(Endpoint($"{server.HttpUrl}/health/live"), default);
        Assert.False(r.Up);
        Assert.Contains("bloqueado", r.Error);
    }

    [Fact]
    public async Task Webhook_client_refuses_metadata_endpoint()
    {
        using var http = new HttpClient(OutboundGuard.Handler(allowPrivate: true));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => new WebhookSender(http)
            .SendAsync(new Dictionary<string, string> { ["url"] = "http://169.254.169.254/hook" }, null, Message(), default));
        Assert.Contains("bloqueado", ex.InnerException?.Message ?? ex.Message);
    }
}
