using System.Net;
using System.Text;
using System.Text.Json;
using Bonomi.BIM.Application.Acronis;
using Bonomi.BIM.Infrastructure.Acronis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Faz o papel da API do Acronis Cyber Protect Cloud (SDD §28.2): token, token do cliente e resource_statuses paginado.</summary>
public sealed class FakeAcronisServer : IAsyncLifetime
{
    private WebApplication? _app;
    public string Url { get; private set; } = "";
    public List<string> Log { get; } = [];
    public int TokenCalls;
    public bool RejectAll { get; set; }

    public static string Basic(string id, string secret) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{id}:{secret}"));

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.MapPost("/api/2/idp/token", async (HttpRequest r) =>
        {
            Interlocked.Increment(ref TokenCalls);
            var form = await r.ReadFormAsync();
            lock (Log) Log.Add($"token {form["grant_type"]}");
            if (RejectAll || r.Headers.Authorization != Basic("client-1", "segredo-acronis") || form["grant_type"] != "client_credentials")
                return Results.Json(new { error = "invalid_client" }, statusCode: 401);
            return Results.Json(new { access_token = "base-token", token_type = "bearer", expires_on = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds() });
        });
        _app.MapPost("/bc/idp/token", async (HttpRequest r) =>
        {
            var form = await r.ReadFormAsync();
            lock (Log) Log.Add($"tenant {form["scope"]}");
            return r.Headers.Authorization == "Bearer base-token" && form["assertion"] == "base-token"
                   && form["grant_type"] == "urn:ietf:params:oauth:grant-type:jwt-bearer"
                ? Results.Json(new { access_token = "tenant-token", expires_on = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds() })
                : Results.StatusCode(403);
        });
        _app.MapGet("/api/resource_management/v4/resource_statuses", (HttpRequest r) =>
        {
            lock (Log) Log.Add($"statuses {r.Headers.Authorization} {r.QueryString}");
            if (!r.Headers.Authorization.ToString().StartsWith("Bearer ")) return Results.StatusCode(401);
            var after = r.Query["after"].ToString();
            object Item(string id, string name, string status, string? lastSuccess) => new
            {
                context = new { id, name, user_defined_name = (string?)null, type = "resource.machine" },
                aggregate = new { status, names = "Diário SQL;Antivírus" },
                policies = new object[]
                {
                    new { type = "policy.backup.machine", last_run = "2026-12-10T03:00:00Z", last_success_run = lastSuccess, next_run = "2026-12-11T03:00:00Z" },
                    new { type = "policy.security.antimalware_protection", last_run = "2026-12-10T05:00:00Z", last_success_run = "2026-12-10T05:00:00Z" },
                },
            };
            return after switch
            {
                "" => Results.Json(new { items = new[] { Item("a", "SQL-01", "ok", "2026-12-10T03:00:00Z") }, paging = new { cursors = new { after = "c2" } } }),
                "c2" => Results.Json(new { items = new[] { Item("b", "NOTEBOOK", "critical", null) }, paging = new { cursors = new { after = (string?)null } } }),
                _ => Results.StatusCode(400),
            };
        });
        await _app.StartAsync();
        Url = _app.Urls.First();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}

[Trait("Module", "MOD-07")]
public sealed class AcronisClientTests(FakeAcronisServer server) : IClassFixture<FakeAcronisServer>
{
    private AcronisHttpClient Client() => new(new HttpClient());

    [Fact, Trait("Req", "RF071")]
    public async Task Reads_all_pages_with_client_credentials_token()
    {
        var machines = await Client().ListStatusesAsync(new AcronisConnection(server.Url, "client-1", "segredo-acronis", null), default);

        Assert.Equal(["a", "b"], machines.Select(m => m.Id));
        var a = machines[0];
        Assert.Equal(("SQL-01", "ok", "Diário SQL;Antivírus"), (a.Name, a.Status, a.PlanNames));
        Assert.Equal(2, a.Policies.Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 3, 0, 0, TimeSpan.Zero), a.Policies[0].LastSuccessRun);
        Assert.Null(machines[1].Policies[0].LastSuccessRun);
        Assert.Contains(server.Log, l => l.StartsWith("statuses Bearer base-token") && l.Contains("type=resource.machine"));
        Assert.Contains(server.Log, l => l.Contains("after=c2"));
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Partner_client_exchanges_for_tenant_token_and_token_is_cached()
    {
        const string tenant = "6a1b6b2e-6f1c-4b9a-9a55-2f1e8f0b7c11";
        var client = Client();
        var conn = new AcronisConnection(server.Url, "client-1", "segredo-acronis", tenant);
        var before = server.TokenCalls;
        await client.ListStatusesAsync(conn, default);
        await client.ListStatusesAsync(conn, default);
        Assert.Equal(1, server.TokenCalls - before);
        Assert.Contains(server.Log, l => l == $"tenant urn:acronis.com:tenant-id:{tenant}");
        Assert.Contains(server.Log, l => l.StartsWith("statuses Bearer tenant-token"));
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Wrong_secret_names_the_status_but_not_the_secret()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Client().ListStatusesAsync(new AcronisConnection(server.Url, "client-1", "SEGREDO-ERRADO", null), default));
        Assert.Contains("401", ex.Message);
        Assert.DoesNotContain("SEGREDO-ERRADO", ex.Message);
    }
}
