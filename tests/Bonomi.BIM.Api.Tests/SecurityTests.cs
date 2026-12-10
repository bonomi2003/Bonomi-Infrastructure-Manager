using System.Net;
using System.Net.Http.Json;
using Bonomi.BIM.Contracts.Monitoring;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Pentest interno automatizado (SDD §18.5).</summary>
[Trait("Category", "Security")]
public sealed class SecurityTests(BimApiFactory f) : IClassFixture<BimApiFactory>
{
    /// <summary>Rotas que podem responder sem usuário: login/identidade, health checks e canais com autenticação própria (agentes).</summary>
    private static readonly string[] Anonymous =
    [
        "/health/", "/api/v1/agents/enroll",
        // Pacotes e instaladores do agente (SDD §29, D49): só leitura, nada secreto; quem autoriza é o token do cadastro.
        "/agent/packages", "/agent/install.ps1", "/agent/install.sh",
        // Identity: login e refresh são anônimos por natureza; as rotas de autocadastro e recuperação respondem 404 (UseBlockedIdentityRoutes).
        "/api/v1/auth/login", "/api/v1/auth/refresh", "/api/v1/auth/register", "/api/v1/auth/confirmEmail", "/api/v1/auth/resendConfirmationEmail",
        "/api/v1/auth/forgotPassword", "/api/v1/auth/resetPassword",
        // Heartbeat REST legado: autenticado pela credencial do agente no serviço (ServerService.RecordHeartbeatAsync).
        "/api/v1/agents/{id:guid}/heartbeat",
        // gRPC dos agentes: só na porta mTLS com certificado de cliente obrigatório (conferido no teste abaixo).
        "/bonomi.bim.agents.v1.AgentGateway/", "/{unimplementedService}/",
    ];

    [Fact]
    public void Agent_grpc_routes_only_answer_on_the_mtls_port()
    {
        _ = f.CreateClient();
        var grpc = f.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.Contains("bonomi.bim.agents.v1.AgentGateway")).ToList();
        Assert.NotEmpty(grpc);
        Assert.All(grpc, e => Assert.Contains(e.Metadata.GetMetadata<IHostMetadata>()!.Hosts, h => h.EndsWith(":8443")));
    }

    [Fact]
    public void Every_route_requires_authorization_unless_explicitly_allowed()
    {
        _ = f.CreateClient();
        var routes = f.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        Assert.NotEmpty(routes);
        var open = routes
            .Where(e => e.Metadata.GetMetadata<IAuthorizeData>() is null || e.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .Select(e => "/" + e.RoutePattern.RawText!.TrimStart('/'))
            .Where(p => !Anonymous.Any(a => p.StartsWith(a, StringComparison.OrdinalIgnoreCase)))
            .Distinct().Order().ToList();
        Assert.True(open.Count == 0, "Rotas sem autorização: " + string.Join(", ", open));
    }

    [Fact]
    public async Task Responses_carry_security_headers()
    {
        var r = await f.CreateClient().GetAsync("/api/v1/users/me");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", r.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("default-src 'none'", r.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact, Trait("Req", "RNF003")]
    public async Task Hsts_is_sent_only_when_enabled()
    {
        var off = await f.CreateClient().GetAsync("/api/v1/users/me");
        Assert.False(off.Headers.Contains("Strict-Transport-Security"));

        using var withHsts = f.WithWebHostBuilder(b => b.UseSetting("Security:Hsts", "true"));
        var on = await withHsts.CreateClient().GetAsync("/api/v1/users/me");
        Assert.Equal("max-age=31536000", on.Headers.GetValues("Strict-Transport-Security").Single());
    }

    [Fact]
    public async Task OpenApi_document_requires_login()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync("/openapi/v1.json")).StatusCode);
        var admin = await f.CreateAdminClientAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/openapi/v1.json")).StatusCode);
    }

    [Fact]
    public async Task Self_registration_and_password_reset_are_disabled()
    {
        var c = f.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsJsonAsync("/api/v1/auth/register", new { email = "x@y.z", password = "Abcdef!12345" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsJsonAsync("/api/v1/auth/forgotPassword", new { email = "x@y.z" })).StatusCode);
    }

    [Fact]
    public async Task Channel_secret_never_reaches_audit_or_api()
    {
        var admin = await f.CreateAdminClientAsync();
        var resp = await admin.PutAsJsonAsync("/api/v1/notification-channels/telegram",
            new SaveNotificationChannelRequest(true, new Dictionary<string, string> { ["chatId"] = "1" }, "999:SEGREDO-DO-BOT"));
        Assert.True(resp.IsSuccessStatusCode);
        Assert.DoesNotContain("SEGREDO-DO-BOT", await admin.GetStringAsync("/api/v1/audit/export"));
        Assert.DoesNotContain("SEGREDO-DO-BOT", await admin.GetStringAsync("/api/v1/notification-channels"));
    }
}

public sealed class RateLimitedBimApiFactory : BimApiFactory
{
    protected override int AuthRateLimit => 3;
}

[Trait("Category", "Security")]
public sealed class AuthRateLimitTests(RateLimitedBimApiFactory f) : IClassFixture<RateLimitedBimApiFactory>
{
    [Fact]
    public async Task Login_attempts_are_limited_per_client()
    {
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++) codes.Add((await f.LoginAsync(BimApiFactory.AdminEmail, "senha-errada-" + i)).StatusCode);
        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized,
            HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests], codes);
    }
}
