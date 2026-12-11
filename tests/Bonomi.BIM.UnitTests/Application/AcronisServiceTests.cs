using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Acronis;
using Bonomi.BIM.Application.Monitoring;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Application.Sync;
using Bonomi.BIM.Contracts.Acronis;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Acronis;
using Bonomi.BIM.Domain.Alerts;

namespace Bonomi.BIM.UnitTests.Application;

internal sealed class InMemoryAcronisRepository : IAcronisRepository
{
    public List<AcronisIntegration> Integrations { get; } = new();
    /// <summary>A conta original (id ...ac01), usada pelas rotas antigas.</summary>
    public AcronisIntegration? Integration => Integrations.FirstOrDefault(i => i.Id == AcronisIntegration.SingletonId);
    public List<AcronisWorkload> Workloads { get; } = new();
    public Task<IReadOnlyList<AcronisIntegration>> ListIntegrationsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AcronisIntegration>>(Integrations.ToList());
    public Task AddIntegrationAsync(AcronisIntegration integration, CancellationToken ct) { Integrations.Add(integration); return Task.CompletedTask; }
    public Task RemoveIntegrationAsync(AcronisIntegration integration, CancellationToken ct) { Integrations.Remove(integration); return Task.CompletedTask; }
    public Task<IReadOnlyList<AcronisWorkload>> ListWorkloadsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AcronisWorkload>>(Workloads.ToList());
    public Task AddWorkloadAsync(AcronisWorkload workload, CancellationToken ct) { Workloads.Add(workload); return Task.CompletedTask; }
    public Task RemoveWorkloadAsync(AcronisWorkload workload, CancellationToken ct) { Workloads.Remove(workload); return Task.CompletedTask; }
    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
}

internal sealed class FakeAcronisClient : IAcronisClient
{
    public List<AcronisResourceStatus> Machines { get; } = new();
    /// <summary>Máquinas por client id, para simular contas diferentes; sem entrada, usa <see cref="Machines"/>.</summary>
    public Dictionary<string, List<AcronisResourceStatus>> ByClient { get; } = new();
    public string? Fail { get; set; }
    public List<AcronisConnection> Calls { get; } = new();

    public Task<IReadOnlyList<AcronisResourceStatus>> ListStatusesAsync(AcronisConnection connection, CancellationToken ct)
    {
        Calls.Add(connection);
        if (Fail is not null) throw new HttpRequestException(Fail);
        var list = ByClient.TryGetValue(connection.ClientId, out var m) ? m : Machines;
        return Task.FromResult<IReadOnlyList<AcronisResourceStatus>>(list.ToList());
    }
}

[Trait("Module", "MOD-07")]
public class AcronisServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Actor Ops = new("ops@bonomi", "10.0.0.9");
    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _servers = new();
    private readonly InMemoryAcronisRepository _repo = new();
    private readonly FakeAcronisClient _client = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly AcronisService _sut;

    public AcronisServiceTests() => _sut = new AcronisService(_repo, _client, _servers, new FakeSecretProtector(), _audit, _clock);

    private static AcronisResourceStatus Machine(string id, string name, string status, double hoursSinceSuccess) => new(id, name, status, "Diário",
        [new AcronisPolicyStatus("policy.backup.machine", Now.AddHours(-hoursSinceSuccess), Now.AddHours(-hoursSinceSuccess), Now.AddHours(1))]);

    private Task<AcronisIntegrationDto> ConfigureAsync(string? secret = "segredo-acronis")
        => _sut.SaveAsync(new SaveAcronisIntegrationRequest(true, "https://br01-cloud.acronis.com", "client-1", null, secret), Ops, default);

    private async Task<Guid> ServerAsync(string name)
    {
        var svc = new ServerService(_servers, _audit, _clock, new FakeCertificateAuthority(), new InMemoryAgentCommandRepository());
        return (await svc.RegisterAsync(new CreateServerRequest(name, null, "10.8.0.11", null, Guid.NewGuid(), null, null, null), Ops, default)).Server.Id;
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Save_protects_secret_audits_and_never_returns_it()
    {
        Assert.False((await _sut.GetAsync(default)).Configured);
        var dto = await ConfigureAsync();
        Assert.True(dto.Configured && dto.SecretConfigured && dto.Enabled);
        Assert.Equal("enc:segredo-acronis", _repo.Integration!.ProtectedSecret);
        Assert.Contains(_audit.Entries, e => e.Action == "acronis.integration.update" && !(e.Details ?? "").Contains("segredo-acronis"));

        await _sut.SaveAsync(new SaveAcronisIntegrationRequest(true, "https://br01-cloud.acronis.com", "client-2", null, null), Ops, default);
        Assert.Equal("enc:segredo-acronis", _repo.Integration!.ProtectedSecret);
        await Assert.ThrowsAsync<DomainException>(() =>
            _sut.SaveAsync(new SaveAcronisIntegrationRequest(true, "http://acronis.exemplo.com", "c", null, null), Ops, default));
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Sync_creates_updates_links_servers_and_marks_removed()
    {
        var sql01 = await ServerAsync("SQL-01");
        await ConfigureAsync();
        _client.Machines.AddRange([Machine("a", "sql-01.bonomi.local", "ok", 5), Machine("b", "NOTEBOOK-ALCIMAR", "warning", 30)]);

        var r = await _sut.SyncAsync(default);
        Assert.True(r.Ok);
        Assert.Equal((2, 2, 0), (r.Machines, r.Added, r.Removed));
        Assert.Equal(new AcronisConnection("https://br01-cloud.acronis.com", "client-1", "segredo-acronis", null), _client.Calls.Single());

        var list = await _sut.ListWorkloadsAsync(default);
        var a = list.Single(w => w.ExternalId == "a");
        Assert.Equal(sql01, a.ServerId);
        Assert.Equal("SQL-01", a.ServerName);
        Assert.Equal(5, a.HoursSinceSuccess!.Value, 3);
        Assert.Null(list.Single(w => w.ExternalId == "b").ServerId);

        _client.Machines.RemoveAt(1);
        _client.Machines[0] = Machine("a", "sql-01.bonomi.local", "error", 1);
        r = await _sut.SyncAsync(default);
        Assert.Equal((1, 0, 1), (r.Machines, r.Added, r.Removed));
        list = await _sut.ListWorkloadsAsync(default);
        Assert.Equal(2, list.Single(w => w.ExternalId == "a").StatusLevel);
        Assert.True(list.Single(w => w.ExternalId == "b").Removed);
        Assert.Equal(Now, (await _sut.GetAsync(default)).LastSyncAt);
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Failed_sync_keeps_machines_and_records_error_without_secret()
    {
        await ConfigureAsync();
        _client.Machines.Add(Machine("a", "SQL-01", "ok", 5));
        await _sut.SyncAsync(default);

        _client.Fail = "HTTP 401 Unauthorized";
        _clock.UtcNow = Now.AddMinutes(10);
        var r = await _sut.SyncAsync(default);
        Assert.False(r.Ok);
        Assert.Contains("401", r.Error);
        Assert.False((await _sut.ListWorkloadsAsync(default)).Single().Removed);
        var dto = await _sut.GetAsync(default);
        Assert.Equal(Now, dto.LastSyncAt);
        Assert.Equal(Now.AddMinutes(10), dto.LastAttemptAt);
        Assert.Contains("401", dto.LastError);
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Sync_is_skipped_when_disabled_or_not_due()
    {
        Assert.False((await _sut.SyncIfDueAsync(TimeSpan.FromMinutes(10), default)) is not null);
        await ConfigureAsync();
        Assert.True((await _sut.SyncIfDueAsync(TimeSpan.FromMinutes(10), default)) is not null);
        _clock.UtcNow = Now.AddMinutes(5);
        Assert.False((await _sut.SyncIfDueAsync(TimeSpan.FromMinutes(10), default)) is not null);
        _clock.UtcNow = Now.AddMinutes(11);
        Assert.True((await _sut.SyncIfDueAsync(TimeSpan.FromMinutes(10), default)) is not null);

        await _sut.SaveAsync(new SaveAcronisIntegrationRequest(false, "https://br01-cloud.acronis.com", "client-1", null, null), Ops, default);
        _clock.UtcNow = Now.AddHours(1);
        Assert.False((await _sut.SyncIfDueAsync(TimeSpan.FromMinutes(10), default)) is not null);
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Test_connection_reports_count_or_error_and_is_audited()
    {
        await Assert.ThrowsAsync<ConflictException>(() => _sut.TestAsync(Ops, default));
        await ConfigureAsync();
        _client.Machines.Add(Machine("a", "SQL-01", "ok", 5));
        Assert.Equal(new AcronisSyncResult(true, 1, 0, 0, null), await _sut.TestAsync(Ops, default));
        _client.Fail = "HTTP 401";
        var r = await _sut.TestAsync(Ops, default);
        Assert.False(r.Ok);
        Assert.Contains(_audit.Entries, e => e.Action == "acronis.test" && e.Result == "Failed");
        Assert.Empty(_repo.Workloads);
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Alerts_open_on_linked_server_and_standalone_machine_and_close_when_back()
    {
        var sql01 = await ServerAsync("SQL-01");
        await ConfigureAsync();
        _client.Machines.AddRange([Machine("a", "SQL-01", "ok", 30), Machine("b", "NOTEBOOK", "error", 1)]);
        await _sut.SyncAsync(default);

        var obs = await AcronisService.ObserveAsync(_repo, _servers.Servers, Now, default);
        var age = obs.Single(o => o.Key.RuleKey == AlertRule.Keys.AcronisBackupAge && o.RootResource == $"server/{sql01}");
        Assert.Equal(30, age.Value!.Value, 3);
        Assert.Contains("SQL-01", age.Message);
        var status = obs.Single(o => o.Key.RuleKey == AlertRule.Keys.AcronisStatus && o.RootResource.StartsWith("acronis/"));
        Assert.Equal(2, status.Value);
        Assert.Equal("NOTEBOOK", status.RootName);
        Assert.StartsWith("acronis/", status.RootResource);
        var sync = obs.Single(o => o.Key.RuleKey == AlertRule.Keys.AcronisSync);
        Assert.Equal(0, sync.Value);

        // Sem sincronizar há 2 h: a regra acronis.sync mede o envelhecimento.
        obs = await AcronisService.ObserveAsync(_repo, _servers.Servers, Now.AddHours(2), default);
        Assert.Equal(120, obs.Single(o => o.Key.RuleKey == AlertRule.Keys.AcronisSync).Value!.Value, 3);
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Removed_machines_and_machines_without_plan_do_not_alert_and_disabled_integration_is_silent()
    {
        await ConfigureAsync();
        _client.Machines.AddRange([Machine("a", "A", "ok", 1), new AcronisResourceStatus("b", "B", "no_policies_applied", null, [])]);
        await _sut.SyncAsync(default);
        _client.Machines.RemoveAt(0);
        await _sut.SyncAsync(default);
        var obs = await AcronisService.ObserveAsync(_repo, [], Now, default);
        Assert.DoesNotContain(obs, o => o.Key.RuleKey is AlertRule.Keys.AcronisBackupAge or AlertRule.Keys.AcronisStatus);

        await _sut.SaveAsync(new SaveAcronisIntegrationRequest(false, "https://br01-cloud.acronis.com", "client-1", null, null), Ops, default);
        Assert.Empty(await AcronisService.ObserveAsync(_repo, [], Now, default));
    }
}
