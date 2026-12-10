using System.Net;
using System.Net.Http.Json;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Sync;
using Bonomi.BIM.Contracts.Users;
using Grpc.Core;
using Microsoft.AspNetCore.SignalR.Client;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Sprint 5 sobre a API real: cadastro de grupo, atribuições e estado das réplicas via mTLS (SDD §15).</summary>
[Trait("Req", "RF079")]
public sealed class SyncApiTests : IClassFixture<KestrelBimFactory>, IDisposable
{
    private readonly KestrelBimFactory _f;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bim-sync-{Guid.NewGuid()}");

    public SyncApiTests(KestrelBimFactory f)
    {
        _f = f;
        _f.StartServer();
    }

    // LSN acima da precisão de double: precisa chegar intacto.
    private const decimal BigLsn = 46000000123456700001m;

    private static DatabaseReport Db(string name)
        => new("MSSQLSERVER", "16.0.4135.4", "Express Edition (64-bit)", 4, name, "ONLINE", "FULL", 1_000_000, 300_000, 10_000, 1);

    private async Task<(Guid Primary, Guid Secondary, GrpcAgentGatewayClient P, GrpcAgentGatewayClient S, SyncGroupDto Group)> GroupAsync(string suffix)
    {
        var db = $"Fiado{suffix}";
        var (primaryId, _, ps) = await _f.EnrollMtlsAgentAsync($"SQL-P{suffix}", _dir);
        var (secondaryId, _, ss) = await _f.EnrollMtlsAgentAsync($"SQL-S{suffix}", _dir);
        var p = new GrpcAgentGatewayClient(_f.GatewayUrl, ps);
        var s = new GrpcAgentGatewayClient(_f.GatewayUrl, ss);
        await p.ReportDatabasesAsync([Db(db)], default);
        var admin = await _f.RestClientAsync();
        var resp = await admin.PostAsJsonAsync("api/v1/sync-groups",
            new CreateSyncGroupRequest($"GRUPO-{suffix}", primaryId, [db], [new SyncSecondaryRequest(secondaryId, $"/inbox/{suffix}")]));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (primaryId, secondaryId, p, s, (await resp.Content.ReadFromJsonAsync<SyncGroupDto>())!);
    }

    [Fact, Trait("Req", "RF083")]
    public async Task Group_creation_queues_the_initial_full_backup_on_the_primary()
    {
        var (_, _, p, s, group) = await GroupAsync("1");
        using var _p = p; using var _s = s;

        Assert.Equal("Initializing", group.State);
        var cmd = Assert.Single(await p.PullCommandsAsync(10, default));
        Assert.Equal("BackupFull", cmd.Type);
        Assert.Contains("Fiado1", cmd.Payload);
    }

    [Fact, Trait("Req", "RF098")]
    public async Task Agents_receive_their_assignments_over_mtls()
    {
        var (_, _, p, s, group) = await GroupAsync("2");
        using var _p = p; using var _s = s;

        var primary = Assert.Single(await p.GetSyncAssignmentsAsync(default));
        Assert.Equal("Primary", primary.Role);
        Assert.Equal(["/inbox/2"], primary.Destinations);
        var secondary = Assert.Single(await s.GetSyncAssignmentsAsync(default));
        Assert.Equal(group.Id, secondary.GroupId);
        Assert.Equal("Secondary", secondary.Role);
        Assert.Equal(["Fiado2"], secondary.Databases);
    }

    [Fact, Trait("Req", "RF089"), Trait("CT", "CT010")]
    public async Task Replica_status_keeps_exact_lsn_lag_and_deduplicated_history()
    {
        var (_, _, p, s, group) = await GroupAsync("3");
        using var _p = p; using var _s = s;
        var uuid = Guid.NewGuid();
        var report = new SyncStatusReport(group.Id,
            [new ReplicaStatusReport("Fiado3", "RESTORING", BigLsn, DateTimeOffset.UtcNow.AddSeconds(-8), 0, null, null)],
            [new SyncOperationReport("Fiado3", "Restore", "Fiado3_LOG_1.trn", uuid, BigLsn - 10, BigLsn, true, null, DateTimeOffset.UtcNow)]);

        await s.ReportSyncStatusAsync(report, default);
        await s.ReportSyncStatusAsync(report, default);

        var admin = await _f.RestClientAsync();
        var detail = (await admin.GetFromJsonAsync<SyncGroupDto>($"api/v1/sync-groups/{group.Id}"))!;
        var replica = Assert.Single(detail.Replicas);
        Assert.Equal("Healthy", replica.State);
        Assert.Equal("46000000123456700001", replica.RestoredLsn);
        Assert.InRange(replica.LagSeconds!.Value, 7, 30);
        var ops = (await admin.GetFromJsonAsync<List<SyncOperationDto>>($"api/v1/sync-groups/{group.Id}/operations"))!;
        Assert.Equal("46000000123456700001", Assert.Single(ops).LastLsn);
    }

    [Fact, Trait("Req", "RF097"), Trait("Req", "RF099")]
    public async Task Primary_report_is_a_quorum_vote_and_never_creates_replica_state()
    {
        var (_, _, p, s, group) = await GroupAsync("4");
        using var _p = p; using var _s = s;
        await p.ReportSyncStatusAsync(new SyncStatusReport(group.Id,
            [new ReplicaStatusReport("Fiado4", "RESTORING", BigLsn, DateTimeOffset.UtcNow, 0, null, null)], []) { SqlReachable = true }, default);

        var admin = await _f.RestClientAsync();
        var detail = (await admin.GetFromJsonAsync<SyncGroupDto>($"api/v1/sync-groups/{group.Id}"))!;
        var replica = Assert.Single(detail.Replicas); // só o secundário, ainda sem relatório
        Assert.Equal("SQL-S4", replica.ServerName);
        Assert.Null(replica.RestoredLsn);
    }

    [Fact, Trait("Req", "RF092")]
    public async Task Pause_and_resume_over_rest()
    {
        var (_, _, p, s, group) = await GroupAsync("5");
        using var _p = p; using var _s = s;
        var admin = await _f.RestClientAsync();

        var paused = await (await admin.PostAsync($"api/v1/sync-groups/{group.Id}/pause", null)).Content.ReadFromJsonAsync<SyncGroupDto>();
        Assert.True(paused!.IsPaused);
        Assert.True(Assert.Single(await s.GetSyncAssignmentsAsync(default)).IsPaused);
        var resumed = await (await admin.PostAsync($"api/v1/sync-groups/{group.Id}/resume", null)).Content.ReadFromJsonAsync<SyncGroupDto>();
        Assert.False(resumed!.IsPaused);
    }

    [Fact]
    public async Task Invalid_group_is_a_validation_problem()
    {
        var (primaryId, _, ps) = await _f.EnrollMtlsAgentAsync("SQL-P6", _dir);
        var (secondaryId, _, _) = await _f.EnrollMtlsAgentAsync("SQL-S6", _dir);
        var admin = await _f.RestClientAsync();
        var resp = await admin.PostAsJsonAsync("api/v1/sync-groups",
            new CreateSyncGroupRequest("X", primaryId, ["NaoExiste"], [new SyncSecondaryRequest(secondaryId, "/inbox")]));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact, Trait("Req", "RNF005")]
    public async Task Devops_can_read_but_not_manage_sync()
    {
        var admin = await _f.RestClientAsync();
        const string password = "DevOps!Senha-Forte2";
        (await admin.PostAsJsonAsync("api/v1/users", new CreateUserRequest("devops-sync@bim.test", password, ["DevOps"]))).EnsureSuccessStatusCode();
        var devops = await _f.RestClientAsync("devops-sync@bim.test", password);

        Assert.Equal(HttpStatusCode.OK, (await devops.GetAsync("api/v1/sync-groups")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await devops.PostAsJsonAsync("api/v1/sync-groups",
            new CreateSyncGroupRequest("X", Guid.NewGuid(), ["a"], []))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await devops.PostAsync($"api/v1/sync-groups/{Guid.NewGuid()}/pause", null)).StatusCode);
    }

    [Fact, Trait("Req", "RF010")]
    public async Task Hub_pushes_sync_changes()
    {
        var token = await _f.LoginTokenAsync();
        await using var hub = new HubConnectionBuilder()
            .WithUrl($"{_f.RestUrl}hubs/dashboard", o => o.AccessTokenProvider = () => Task.FromResult<string?>(token)).Build();
        var changed = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<Guid>("syncChanged", id => changed.TrySetResult(id));
        await hub.StartAsync();

        var (_, _, p, s, group) = await GroupAsync("7");
        using var _p = p; using var _s = s;

        Assert.Equal(group.Id, await changed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
