using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;

namespace Bonomi.BIM.UnitTests.Application;

public class ServerServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _repo = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly ServerService _sut;
    private static readonly Actor Admin = new("admin@bonomi", "10.0.0.5");
    private static readonly Guid Env = Guid.NewGuid();

    public ServerServiceTests() => _sut = new ServerService(_repo, _audit, _clock);

    private static CreateServerRequest Req(string name = "APP-01") => new(name, "app-01", "10.8.0.11", null, Env, "Hetzner", "FSN1", "Aplicação");

    [Fact, Trait("Req", "US001")]
    public async Task Register_persists_server_returns_token_and_audits()
    {
        var result = await _sut.RegisterAsync(Req(), Admin, default);

        Assert.Equal("Pending", result.Server.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.EnrollmentToken));
        Assert.Single(_repo.Servers);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal("server.register", entry.Action);
        Assert.Equal("admin@bonomi", entry.Actor);
        Assert.DoesNotContain(result.EnrollmentToken, entry.Details ?? ""); // nunca logar segredo
    }

    [Fact, Trait("Req", "RF023")]
    public async Task Enroll_then_heartbeat_marks_server_online_and_stores_metrics()
    {
        var reg = await _sut.RegisterAsync(Req(), Admin, default);

        var enrolled = await _sut.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.0.0"), "10.8.0.11", default);
        await _sut.RecordHeartbeatAsync(enrolled.AgentId, enrolled.Credential,
            new HeartbeatRequest("Ubuntu 24.04", 2, 8_000_000_000, 80_000_000_000, "1.0.0",
                new MetricsPayload(18.5, 34.0, 40.0, 1000, 2000)), default);

        var server = await _sut.GetAsync(reg.Server.Id, default);
        Assert.Equal("Online", server!.Status);
        Assert.Equal(18.5, server.Metrics!.CpuPercent);
        Assert.Single(_repo.Metrics);
        Assert.Contains(_audit.Entries, e => e.Action == "agent.enroll");
    }

    [Fact, Trait("Req", "CT022")]
    public async Task Heartbeat_with_wrong_credential_is_rejected()
    {
        var reg = await _sut.RegisterAsync(Req(), Admin, default);
        var enrolled = await _sut.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.0.0"), "ip", default);

        await Assert.ThrowsAsync<UnauthorizedAgentException>(() =>
            _sut.RecordHeartbeatAsync(enrolled.AgentId, "wrong", HeartbeatRequest.Empty, default));
    }

    [Fact, Trait("Req", "CT022")]
    public async Task Revoked_agent_is_rejected()
    {
        var reg = await _sut.RegisterAsync(Req(), Admin, default);
        var enrolled = await _sut.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.0.0"), "ip", default);

        await _sut.RevokeAgentAsync(enrolled.AgentId, "comprometido", Admin, default);

        await Assert.ThrowsAsync<UnauthorizedAgentException>(() =>
            _sut.RecordHeartbeatAsync(enrolled.AgentId, enrolled.Credential, HeartbeatRequest.Empty, default));
        Assert.Contains(_audit.Entries, e => e.Action == "agent.revoke");
    }

    [Fact]
    public async Task Enroll_with_bad_token_fails_and_is_audited()
    {
        var reg = await _sut.RegisterAsync(Req(), Admin, default);

        await Assert.ThrowsAsync<DomainException>(() =>
            _sut.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, "bad", "1.0.0"), "1.2.3.4", default));
        Assert.Contains(_audit.Entries, e => e.Action == "agent.enroll" && e.Result == "Denied");
    }

    [Fact, Trait("Req", "RF017")]
    public async Task Status_goes_offline_after_silence()
    {
        var reg = await _sut.RegisterAsync(Req(), Admin, default);
        var enrolled = await _sut.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.0.0"), "ip", default);
        await _sut.RecordHeartbeatAsync(enrolled.AgentId, enrolled.Credential, HeartbeatRequest.Empty, default);

        _clock.UtcNow = Now.AddSeconds(90);

        Assert.Equal("Offline", (await _sut.GetAsync(reg.Server.Id, default))!.Status);
    }

    [Fact, Trait("Req", "RF001")]
    public async Task Dashboard_summary_counts_servers_by_status()
    {
        var a = await _sut.RegisterAsync(Req("APP-01"), Admin, default);
        await _sut.RegisterAsync(Req("APP-02"), Admin, default);
        var en = await _sut.EnrollAgentAsync(new EnrollAgentRequest(a.Server.Id, a.EnrollmentToken, "1.0.0"), "ip", default);
        await _sut.RecordHeartbeatAsync(en.AgentId, en.Credential, HeartbeatRequest.Empty, default);

        var summary = await _sut.GetDashboardSummaryAsync(null, default);

        Assert.Equal(2, summary.ServersTotal);
        Assert.Equal(1, summary.ServersOnline);
        Assert.Equal(1, summary.ServersPending);
        Assert.Equal(0, summary.ServersOffline);
        Assert.Equal(2, summary.Servers.Count);
    }

    [Fact, Trait("Req", "RNF015")]
    public async Task List_is_paginated()
    {
        for (var i = 0; i < 5; i++) await _sut.RegisterAsync(Req($"S-{i}"), Admin, default);

        var page = await _sut.ListAsync(null, page: 2, pageSize: 2, default);

        Assert.Equal(5, page.Total);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal("S-2", page.Items[0].Name);
    }

    [Fact, Trait("Req", "RF020")]
    public async Task Maintenance_is_audited()
    {
        var reg = await _sut.RegisterAsync(Req(), Admin, default);
        await _sut.SetMaintenanceAsync(reg.Server.Id, true, Admin, default);
        Assert.Equal("Maintenance", (await _sut.GetAsync(reg.Server.Id, default))!.Status);
        Assert.Contains(_audit.Entries, e => e.Action == "server.maintenance");
    }
}

public class ServerServiceMetricsTimeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(ServerService svc, InMemoryServerRepository repo, Bonomi.BIM.Contracts.Agents.EnrollAgentResponse agent)> Setup()
    {
        var repo = new InMemoryServerRepository();
        var svc = new ServerService(repo, new InMemoryAuditLog(), new FakeClock(Now));
        var reg = await svc.RegisterAsync(new CreateServerRequest("APP-01", null, "10.0.0.1", null, Guid.NewGuid(), null, null, null), new Actor("a", "o"), default);
        var agent = await svc.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.0.0"), "o", default);
        return (svc, repo, agent);
    }

    [Fact, Trait("Req", "RF021")]
    public async Task Metric_keeps_agent_collection_time_when_plausible()
    {
        var (svc, repo, agent) = await Setup();
        var collected = Now.AddMinutes(-10); // reenviado da fila local
        await svc.RecordHeartbeatAsync(agent.AgentId, agent.Credential,
            HeartbeatRequest.Empty with { Metrics = new MetricsPayload(10, 20, 30, 0, 0, collected) }, default);
        Assert.Equal(collected, Assert.Single(repo.Metrics).CollectedAt);
    }

    [Theory]
    [InlineData(-60 * 25)] // mais de 24 h atrás
    [InlineData(5)]        // 5 min no futuro
    public async Task Implausible_collection_time_falls_back_to_reception_time(int minutes)
    {
        var (svc, repo, agent) = await Setup();
        await svc.RecordHeartbeatAsync(agent.AgentId, agent.Credential,
            HeartbeatRequest.Empty with { Metrics = new MetricsPayload(10, 20, 30, 0, 0, Now.AddMinutes(minutes)) }, default);
        Assert.Equal(Now, Assert.Single(repo.Metrics).CollectedAt);
    }
}
