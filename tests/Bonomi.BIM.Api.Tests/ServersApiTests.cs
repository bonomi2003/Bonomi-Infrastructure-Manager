using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Common;
using Bonomi.BIM.Contracts.Servers;

namespace Bonomi.BIM.Api.Tests;

public class ServersApiTests : IClassFixture<BimApiFactory>, IAsyncLifetime
{
    private readonly BimApiFactory _factory;
    private HttpClient _admin = null!;

    public ServersApiTests(BimApiFactory factory) => _factory = factory;

    public async Task InitializeAsync() => _admin = await _factory.CreateAdminClientAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private static CreateServerRequest NewServer(string name) =>
        new(name, null, "10.8.0.11", null, Bonomi.BIM.Domain.Environments.DefaultEnvironment.EnvironmentId, "Hetzner", "FSN1", "Aplicação");

    private async Task<RegisterServerResponse> RegisterAsync(string name)
    {
        var resp = await _admin.PostAsJsonAsync("/api/v1/servers", NewServer(name));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<RegisterServerResponse>())!;
    }

    private async Task<EnrollAgentResponse> EnrollAsync(RegisterServerResponse reg)
    {
        var resp = await _factory.CreateClient().PostAsJsonAsync("/api/v1/agents/enroll",
            new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.0.0"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<EnrollAgentResponse>())!;
    }

    private HttpClient AgentClient(Guid agentId, string credential)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return c;
    }

    [Fact]
    public async Task Health_live_and_ready_respond()
    {
        var c = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/health/ready")).StatusCode);
    }

    [Fact, Trait("Req", "RNF020")]
    public async Task OpenApi_document_is_published()
        => Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync("/openapi/v1.json")).StatusCode); // exige login desde o pentest (SDD §18.5)

    [Fact, Trait("Req", "US001")]
    public async Task Register_returns_token_and_pending_server()
    {
        var reg = await RegisterAsync("APP-01");

        Assert.Equal("Pending", reg.Server.Status);
        Assert.False(string.IsNullOrWhiteSpace(reg.EnrollmentToken));

        var get = await _admin.GetFromJsonAsync<ServerDto>($"/api/v1/servers/{reg.Server.Id}");
        Assert.Equal("APP-01", get!.Name);
    }

    [Fact]
    public async Task Invalid_server_returns_400_problem()
    {
        var resp = await _admin.PostAsJsonAsync("/api/v1/servers", NewServer(""));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal("application/problem+json", resp.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Unknown_server_returns_404()
        => Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/v1/servers/{Guid.NewGuid()}")).StatusCode);

    [Fact, Trait("Req", "US002")]
    public async Task Full_flow_register_enroll_heartbeat_shows_online_in_dashboard()
    {
        var reg = await RegisterAsync("SQL-01");
        var agent = await EnrollAsync(reg);

        var hb = await AgentClient(agent.AgentId, agent.Credential).PostAsJsonAsync($"/api/v1/agents/{agent.AgentId}/heartbeat",
            new HeartbeatRequest("Ubuntu 24.04", 2, 8_000_000_000, 80_000_000_000, "1.0.0", new MetricsPayload(8, 28, 40, 10, 20)));
        Assert.Equal(HttpStatusCode.OK, hb.StatusCode);

        var server = await _admin.GetFromJsonAsync<ServerDto>($"/api/v1/servers/{reg.Server.Id}");
        Assert.Equal("Online", server!.Status);
        Assert.Equal(8, server.Metrics!.CpuPercent);

        var metrics = await _admin.GetFromJsonAsync<List<MetricsDto>>($"/api/v1/servers/{reg.Server.Id}/metrics");
        Assert.Single(metrics!);

        var summary = await _admin.GetFromJsonAsync<DashboardSummaryDto>("/api/v1/dashboard/summary");
        Assert.True(summary!.ServersOnline >= 1);
    }

    [Fact, Trait("Req", "RF023")]
    public async Task Enroll_with_invalid_token_returns_400()
    {
        var reg = await RegisterAsync("APP-02");
        var resp = await _factory.CreateClient().PostAsJsonAsync("/api/v1/agents/enroll", new EnrollAgentRequest(reg.Server.Id, "bad", "1.0.0"));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact, Trait("Req", "CT022")]
    public async Task Heartbeat_with_bad_credential_or_revoked_agent_returns_401()
    {
        var reg = await RegisterAsync("SQL-02");
        var agent = await EnrollAsync(reg);

        var bad = await AgentClient(agent.AgentId, "wrong").PostAsJsonAsync($"/api/v1/agents/{agent.AgentId}/heartbeat", HeartbeatRequest.Empty);
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);

        var revoke = await _admin.PostAsJsonAsync($"/api/v1/agents/{agent.AgentId}/revoke", new RevokeAgentRequest("teste"));
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);

        var afterRevoke = await AgentClient(agent.AgentId, agent.Credential).PostAsJsonAsync($"/api/v1/agents/{agent.AgentId}/heartbeat", HeartbeatRequest.Empty);
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
    }

    [Fact, Trait("Req", "RF020")]
    public async Task Maintenance_endpoint_toggles_status()
    {
        var reg = await RegisterAsync("BIM-01");
        var resp = await _admin.PostAsJsonAsync($"/api/v1/servers/{reg.Server.Id}/maintenance", new MaintenanceRequest(true));
        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);
        Assert.Equal("Maintenance", (await _admin.GetFromJsonAsync<ServerDto>($"/api/v1/servers/{reg.Server.Id}"))!.Status);
    }

    [Fact, Trait("Req", "RNF015")]
    public async Task List_is_paginated()
    {
        await RegisterAsync("P-1"); await RegisterAsync("P-2");
        var page = await _admin.GetFromJsonAsync<PagedResult<ServerDto>>("/api/v1/servers?page=1&pageSize=1");
        Assert.Single(page!.Items);
        Assert.True(page.Total >= 2);
    }

    [Fact, Trait("Req", "RF017")]
    public async Task Update_changes_server_data()
    {
        var reg = await RegisterAsync("EDIT-01");
        var req = NewServer("EDIT-01B") with { PrivateIp = "10.8.0.99" };
        var resp = await _admin.PutAsJsonAsync($"/api/v1/servers/{reg.Server.Id}", req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var dto = await _admin.GetFromJsonAsync<ServerDto>($"/api/v1/servers/{reg.Server.Id}");
        Assert.Equal("EDIT-01B", dto!.Name);
        Assert.Equal("10.8.0.99", dto.PrivateIp);
    }

    [Fact, Trait("Req", "RF017")]
    public async Task Update_with_invalid_data_returns_400()
    {
        var reg = await RegisterAsync("EDIT-02");
        var resp = await _admin.PutAsJsonAsync($"/api/v1/servers/{reg.Server.Id}", NewServer(""));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact, Trait("Req", "RF017")]
    public async Task Remove_requires_reason_and_hides_server()
    {
        var reg = await RegisterAsync("DEL-01");
        var noReason = await _admin.DeleteAsync($"/api/v1/servers/{reg.Server.Id}");
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);

        var resp = await _admin.DeleteAsync($"/api/v1/servers/{reg.Server.Id}?reason=desativado");
        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/v1/servers/{reg.Server.Id}")).StatusCode);
    }
}
