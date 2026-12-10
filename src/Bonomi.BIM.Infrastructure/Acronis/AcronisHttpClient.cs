using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bonomi.BIM.Application.Acronis;
using Bonomi.BIM.Domain.Acronis;

namespace Bonomi.BIM.Infrastructure.Acronis;

/// <summary>
/// Cliente somente leitura da API do Acronis Cyber Protect Cloud (SDD §28.2): token por client_credentials, token do
/// cliente opcional (cliente de API do parceiro) e resource_statuses paginado pelo cursor. Tolerante a campos ausentes.
/// </summary>
public sealed class AcronisHttpClient(HttpClient http, TimeProvider? time = null) : IAcronisClient
{
    public const int MaxPages = 50;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Expires)> _tokens = new();

    public async Task<IReadOnlyList<AcronisResourceStatus>> ListStatusesAsync(AcronisConnection c, CancellationToken ct)
    {
        var token = await TokenAsync(c, ct);
        var list = new List<AcronisResourceStatus>();
        string? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var url = $"{c.DatacenterUrl}/api/resource_management/v4/resource_statuses?type=resource.machine&limit=100"
                      + (after is null ? "" : "&after=" + Uri.EscapeDataString(after));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var doc = await SendAsync(req, c, "estado da proteção", ct);
            var root = doc.RootElement;
            var items = root.TryGetProperty("items", out var it) && it.ValueKind == JsonValueKind.Array ? it : default;
            if (items.ValueKind != JsonValueKind.Array) break;
            foreach (var item in items.EnumerateArray())
                if (Parse(item) is { } m) list.Add(m);
            var next = Str(root, "paging", "cursors", "after");
            if (string.IsNullOrEmpty(next) || next == after || items.GetArrayLength() == 0) break;
            after = next;
        }
        return list;
    }

    private async Task<string> TokenAsync(AcronisConnection c, CancellationToken ct)
    {
        var key = $"{c.DatacenterUrl}|{c.ClientId}|{c.TenantId}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(c.ClientSecret)))}";
        var now = _time.GetUtcNow();
        if (_tokens.TryGetValue(key, out var cached) && cached.Expires - TimeSpan.FromSeconds(60) > now) return cached.Token;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{c.DatacenterUrl}/api/2/idp/token")
        {
            Content = new FormUrlEncodedContent([new("grant_type", "client_credentials")]),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{c.ClientId}:{c.ClientSecret}")));
        var (token, expires) = ReadToken(await SendAsync(req, c, "token", ct), now);

        if (c.TenantId is { } tenant)
        {
            using var t = new HttpRequestMessage(HttpMethod.Post, $"{c.DatacenterUrl}/bc/idp/token")
            {
                Content = new FormUrlEncodedContent([
                    new("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer"), new("assertion", token),
                    new("scope", $"urn:acronis.com:tenant-id:{tenant}")]),
            };
            t.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            (token, expires) = ReadToken(await SendAsync(t, c, "token do cliente", ct), now);
        }
        _tokens[key] = (token, expires);
        return token;
    }

    private static (string Token, DateTimeOffset Expires) ReadToken(JsonDocument doc, DateTimeOffset now)
    {
        using (doc)
        {
            var token = Str(doc.RootElement, "access_token") ?? throw new HttpRequestException("Acronis não devolveu access_token.");
            var expires = doc.RootElement.TryGetProperty("expires_on", out var e) && e.TryGetInt64(out var unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix) : now.AddMinutes(10);
            return (token, expires);
        }
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage req, AcronisConnection c, string what, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var res = await http.SendAsync(req, timeout.Token);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            body = body.Replace(c.ClientSecret, "***", StringComparison.Ordinal);
            throw new HttpRequestException($"Acronis respondeu HTTP {(int)res.StatusCode} ao pedir {what}: {(body.Length > 300 ? body[..300] : body)}");
        }
        try { return JsonDocument.Parse(body); }
        catch (JsonException) { throw new HttpRequestException($"Acronis devolveu uma resposta que não é JSON ao pedir {what}."); }
    }

    private static AcronisResourceStatus? Parse(JsonElement item)
    {
        var id = Str(item, "context", "id");
        if (id is null) return null;
        var name = Str(item, "context", "user_defined_name") is { Length: > 0 } custom ? custom : Str(item, "context", "name") ?? id;
        var policies = new List<AcronisPolicyStatus>();
        if (item.TryGetProperty("policies", out var ps) && ps.ValueKind == JsonValueKind.Array)
            foreach (var p in ps.EnumerateArray())
                policies.Add(new AcronisPolicyStatus(Str(p, "type") ?? "", Date(p, "last_run"), Date(p, "last_success_run"), Date(p, "next_run")));
        return new AcronisResourceStatus(id, name, Str(item, "aggregate", "status") ?? "", Str(item, "aggregate", "names"), policies);
    }

    private static string? Str(JsonElement e, params string[] path)
    {
        foreach (var p in path)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null;
        }
        return e.ValueKind == JsonValueKind.String ? e.GetString() : null;
    }

    private static DateTimeOffset? Date(JsonElement e, string prop)
        => Str(e, prop) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
