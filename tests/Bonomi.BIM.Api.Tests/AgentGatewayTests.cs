using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Servers;
using Grpc.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Bonomi.BIM.Api.Tests;

/// <summary>API real em Kestrel: REST em HTTP e gateway gRPC em HTTPS com certificado de cliente.</summary>
public sealed class KestrelBimFactory : BimApiFactory
{
    public int HttpPort { get; } = FreePort();
    public int GatewayPort { get; } = FreePort();

    public KestrelBimFactory() => UseKestrel();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Http:Port", HttpPort.ToString());
        builder.UseSetting("AgentGateway:Port", GatewayPort.ToString());
        builder.UseSetting("AgentGateway:ServerNames", "localhost");
    }

    public string RestUrl => $"http://localhost:{HttpPort}/";
    public string GatewayUrl => $"https://localhost:{GatewayPort}";

    public async Task<string> LoginTokenAsync(string email = AdminEmail, string password = AdminPassword, string? twoFactorCode = null)
    {
        using var http = new HttpClient { BaseAddress = new Uri(RestUrl) };
        var login = await http.PostAsJsonAsync("api/v1/auth/login", new { email, password, twoFactorCode });
        login.EnsureSuccessStatusCode();
        return (await login.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    public async Task<HttpClient> RestClientAsync(string email = AdminEmail, string password = AdminPassword, string? twoFactorCode = null)
    {
        var http = new HttpClient { BaseAddress = new Uri(RestUrl) };
        http.DefaultRequestHeaders.Authorization = new("Bearer", await LoginTokenAsync(email, password, twoFactorCode));
        return http;
    }

    /// <summary>Cadastra um servidor e registra um agente com certificado mTLS.</summary>
    public async Task<(Guid ServerId, EnrollAgentResponse Agent, AgentCertificateStore Store)> EnrollMtlsAgentAsync(string name, string dir)
    {
        var admin = await RestClientAsync();
        var reg = await (await admin.PostAsJsonAsync("api/v1/servers",
            new CreateServerRequest(name, null, "10.8.0.21", null, Bonomi.BIM.Domain.Environments.DefaultEnvironment.EnvironmentId, null, null, null))).Content.ReadFromJsonAsync<RegisterServerResponse>();

        var store = new AgentCertificateStore(Path.Combine(dir, name));
        var csr = store.CreatePendingCsr(name);
        using var http = new HttpClient { BaseAddress = new Uri(RestUrl) };
        var resp = await http.PostAsJsonAsync("api/v1/agents/enroll", new EnrollAgentRequest(reg!.Server.Id, reg.EnrollmentToken, "1.1.0", csr));
        resp.EnsureSuccessStatusCode();
        var agent = (await resp.Content.ReadFromJsonAsync<EnrollAgentResponse>())!;
        store.CompletePending(agent.CertificatePem!, agent.CaCertificatePem!);
        return (reg.Server.Id, agent, store);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

[Trait("Req", "RF025")]
public sealed class AgentGatewayTests : IClassFixture<KestrelBimFactory>, IDisposable
{
    private readonly KestrelBimFactory _f;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bim-gw-{Guid.NewGuid()}");

    public AgentGatewayTests(KestrelBimFactory f)
    {
        _f = f;
        _f.StartServer();
    }

    private Task<HttpClient> AdminAsync() => _f.RestClientAsync();

    private Task<(Guid ServerId, EnrollAgentResponse Agent, AgentCertificateStore Store)> EnrollAsync(string name)
        => _f.EnrollMtlsAgentAsync(name, _dir);

    private static HeartbeatRequest Hb => new("Ubuntu", 2, 8_000, 80_000, "1.1.0", new MetricsPayload(12, 34, 56, 0, 0, DateTimeOffset.UtcNow));

    [Fact]
    public async Task Agent_with_issued_certificate_sends_heartbeat_over_mtls()
    {
        var (serverId, _, store) = await EnrollAsync("SQL-01");
        using var gateway = new GrpcAgentGatewayClient(_f.GatewayUrl, store);

        await gateway.SendAsync(Hb, default);

        var server = await (await AdminAsync()).GetFromJsonAsync<ServerDto>($"api/v1/servers/{serverId}");
        Assert.Equal("Online", server!.Status);
        Assert.Equal(12, server.Metrics!.CpuPercent);
    }

    [Fact]
    public async Task Connection_without_client_certificate_is_refused()
    {
        var (_, agent, store) = await EnrollAsync("SQL-02");
        var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var channel = global::Grpc.Net.Client.GrpcChannel.ForAddress(_f.GatewayUrl, new() { HttpHandler = handler });
        var client = new Bonomi.BIM.Contracts.Grpc.AgentGateway.AgentGatewayClient(channel);

        await Assert.ThrowsAnyAsync<Exception>(async () => await client.HeartbeatAsync(new()));
    }

    [Fact]
    public async Task Certificate_from_another_authority_is_refused()
    {
        var foreign = Bonomi.BIM.Infrastructure.Security.AgentCertificateAuthority.CreateEphemeral();
        var store = new AgentCertificateStore(Path.Combine(_dir, "rogue"));
        var issued = foreign.IssueAgentCertificate(store.CreatePendingCsr("rogue"), Guid.NewGuid(), DateTimeOffset.UtcNow);
        // confia no servidor real para isolar a falha no certificado de cliente
        var (_, legit, _) = await EnrollAsync("SQL-03");
        store.CompletePending(issued.CertificatePem, legit.CaCertificatePem!);

        using var gateway = new GrpcAgentGatewayClient(_f.GatewayUrl, store);
        await Assert.ThrowsAnyAsync<Exception>(() => gateway.SendAsync(Hb, default));
    }

    [Fact, Trait("Req", "CT022")]
    public async Task Revoked_agent_is_rejected_on_the_gateway()
    {
        var (_, agent, store) = await EnrollAsync("SQL-04");
        var admin = await AdminAsync();
        (await admin.PostAsJsonAsync($"api/v1/agents/{agent.AgentId}/revoke", new RevokeAgentRequest("teste"))).EnsureSuccessStatusCode();

        using var gateway = new GrpcAgentGatewayClient(_f.GatewayUrl, store);
        var ex = await Assert.ThrowsAsync<RpcException>(() => gateway.SendAsync(Hb, default));
        Assert.Equal(StatusCode.PermissionDenied, ex.StatusCode);
    }

    [Fact]
    public async Task Certificate_rotation_replaces_the_old_certificate()
    {
        var (_, _, store) = await EnrollAsync("SQL-05");
        var oldDir = Path.Combine(_dir, "SQL-05-old");
        CopyDir(Path.Combine(_dir, "SQL-05"), oldDir);

        using (var gateway = new GrpcAgentGatewayClient(_f.GatewayUrl, store))
            await gateway.RenewCertificateAsync(store, default);

        using (var renewed = new GrpcAgentGatewayClient(_f.GatewayUrl, new AgentCertificateStore(Path.Combine(_dir, "SQL-05"))))
            await renewed.SendAsync(Hb, default);

        using var old = new GrpcAgentGatewayClient(_f.GatewayUrl, new AgentCertificateStore(oldDir));
        var ex = await Assert.ThrowsAsync<RpcException>(() => old.SendAsync(Hb, default));
        Assert.Equal(StatusCode.PermissionDenied, ex.StatusCode);
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }
}
