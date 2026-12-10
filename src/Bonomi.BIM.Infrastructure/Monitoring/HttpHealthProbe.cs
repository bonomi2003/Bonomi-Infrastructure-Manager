using System.Diagnostics;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Monitoring;
using Bonomi.BIM.Domain.Applications;

namespace Bonomi.BIM.Infrastructure.Monitoring;

/// <summary>
/// Checagem HTTP/HTTPS (RF117–RF119, SDD §17.1). Lê a validade do certificado no handshake; certificado inválido é falha.
/// Um HttpClient próprio, sem proxy e sem seguir redirecionamentos (o health check deve responder ele mesmo).
/// </summary>
public sealed class HttpHealthProbe : IHealthProbe, IDisposable
{
    private readonly IClock _clock;
    private readonly HttpClient _client;
    private readonly AsyncLocal<CertificateCapture?> _capture = new();

    private sealed class CertificateCapture
    {
        public DateTimeOffset? ExpiresAt;
        public SslPolicyErrors Errors;
    }

    public HttpHealthProbe(IClock clock, bool acceptInvalidCertificates = false)
    {
        _clock = clock;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                {
                    if (_capture.Value is { } c)
                    {
                        if (cert is X509Certificate2 x) c.ExpiresAt = new DateTimeOffset(x.NotAfter.ToUniversalTime());
                        else if (cert is not null) c.ExpiresAt = new DateTimeOffset(new X509Certificate2(cert).NotAfter.ToUniversalTime());
                        c.Errors = errors;
                    }
                    return acceptInvalidCertificates || errors == SslPolicyErrors.None;
                },
            },
        };
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("BIM-HealthCheck/1.0");
    }

    public async Task<HealthCheckResult> CheckAsync(HealthEndpoint endpoint, CancellationToken ct)
    {
        var at = _clock.UtcNow;
        var capture = new CertificateCapture();
        _capture.Value = capture;
        var sw = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(endpoint.TimeoutMs);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, endpoint.Url);
            // Conexão nova por checagem em HTTPS para sempre ler o certificado atual.
            if (endpoint.Url.StartsWith("https", StringComparison.OrdinalIgnoreCase)) req.Headers.ConnectionClose = true;
            if (endpoint.AuthHeader is { } h && h.IndexOf(':') is var i and > 0)
                req.Headers.TryAddWithoutValidation(h[..i].Trim(), h[(i + 1)..].Trim());
            using var res = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var ms = (int)sw.ElapsedMilliseconds;
            var ok = (int)res.StatusCode == endpoint.ExpectedStatus;
            return new HealthCheckResult(at, ok, (int)res.StatusCode, ms, ok ? null : $"HTTP {(int)res.StatusCode} (esperado {endpoint.ExpectedStatus})", capture.ExpiresAt);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new HealthCheckResult(at, false, null, (int)sw.ElapsedMilliseconds, $"Sem resposta em {endpoint.TimeoutMs} ms", capture.ExpiresAt);
        }
        catch (HttpRequestException ex)
        {
            var error = capture.Errors != SslPolicyErrors.None ? $"Certificado inválido ({capture.Errors})" : ex.InnerException?.Message ?? ex.Message;
            return new HealthCheckResult(at, false, null, (int)sw.ElapsedMilliseconds, error, capture.ExpiresAt);
        }
        finally
        {
            _capture.Value = null;
        }
    }

    public void Dispose() => _client.Dispose();
}
