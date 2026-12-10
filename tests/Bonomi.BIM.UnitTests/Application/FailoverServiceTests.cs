using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Failover;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Application.Sync;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Databases;
using Bonomi.BIM.Contracts.Failover;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Contracts.Sync;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Replication;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.UnitTests.Application;

[Trait("Module", "MOD-08")]
public partial class FailoverServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly Actor Dba = new("dba@bonomi", "10.0.0.7", Guid.NewGuid(), ["DatabaseAdmin"]);
    private static readonly Actor Approver = new("aprovador@bonomi", "10.0.0.8", Guid.NewGuid(), ["Approver"]);

    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _servers = new();
    private readonly InMemoryDatabaseRepository _dbs = new();
    private readonly InMemoryAgentCommandRepository _commands = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly InMemorySyncRepository _sync = new();
    private readonly InMemoryFailoverRepository _failovers = new();
    private readonly ServerService _serverService;
    private readonly DatabaseService _databases;
    private readonly SyncService _syncService;
    private FailoverService _sut;

    private Node _sql01 = null!, _sql02 = null!, _witness = null!;
    private SyncGroupDto _group = null!;

    public FailoverServiceTests()
    {
        _serverService = new ServerService(_servers, _audit, _clock, new FakeCertificateAuthority(), _commands, _notifier);
        _databases = new DatabaseService(_servers, _dbs, _commands, _audit, _clock, _notifier);
        _syncService = new SyncService(_servers, _dbs, _sync, _commands, _audit, _clock, _notifier);
        _sut = NewService();
    }

    private FailoverService NewService() => new(_servers, _dbs, _sync, _failovers, _commands, _audit, _clock, _notifier);

    private sealed record Node(Guid ServerId, Guid AgentId, string Thumb);

    private async Task<Node> AgentAsync(string name, params DatabaseReport[] dbs)
    {
        var reg = await _serverService.RegisterAsync(new CreateServerRequest(name, null, "10.8.0." + (_servers.Servers.Count + 20), null, Guid.NewGuid(), null, null, null), Dba, default);
        var en = await _serverService.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.6.0", "CSR"), "ip", default);
        var node = new Node(reg.Server.Id, en.AgentId, _servers.Servers.Single(s => s.Id == reg.Server.Id).Agent!.CertificateThumbprint!);
        if (dbs.Length > 0) await _databases.ReportDatabasesAsync(node.AgentId, node.Thumb, dbs, default);
        return node;
    }

    private static DatabaseReport Db(string name) => new("MSSQLSERVER", "16.0.4135.4", "Developer", 4, name, "ONLINE", "FULL", 1_000_000, 300_000, 50_000, 1);

    private void Heartbeat(params Node[] nodes)
    {
        foreach (var n in nodes) _servers.Servers.Single(s => s.Id == n.ServerId).RecordHeartbeat(new Heartbeat("Linux", 2, 1, 1, "1.6.0"), _clock.UtcNow);
    }

    private async Task SetupAsync(bool witness = true)
    {
        _sql01 = await AgentAsync("SQL-01", Db("LabDb"));
        _sql02 = await AgentAsync("SQL-02");
        _witness = await AgentAsync("WITNESS-01");
        _group = await _syncService.CreateGroupAsync(new CreateSyncGroupRequest("Lab", _sql01.ServerId, ["LabDb"],
            [new SyncSecondaryRequest(_sql02.ServerId, "/ship/sql02")], 10), Dba, default);
        await _sut.ConfigureAsync(_group.Id, new FailoverSettingsRequest(
            [new MemberEndpointRequest(_sql01.ServerId, "sql01:1433"), new MemberEndpointRequest(_sql02.ServerId, "sql02:1433")],
            witness ? [_witness.ServerId] : []), Dba, default);
        Heartbeat(_sql01, _sql02, _witness);
        await ReplicaAsync();
        // último backup conhecido do primário: 30 s depois do ponto restaurado na réplica
        await _databases.ReportBackupAsync(_sql01.AgentId, _sql01.Thumb, Backup("LabDb", Now.AddSeconds(-10)), default);
    }

    private static BackupReport Backup(string db, DateTimeOffset finished) => new("MSSQLSERVER", db, "TransactionLog", true, null, "f.trn", "/b/f.trn",
        1000, new string('a', 64), 100m, 200m, 100m, 50m, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), finished.AddSeconds(-2), finished);

    private Task ReplicaAsync(string state = "RESTORING", string? block = null)
        => _syncService.ReportStatusAsync(_sql02.AgentId, _sql02.Thumb, new SyncStatusReport(_group.Id,
            [new ReplicaStatusReport("LabDb", state, 900m, Now.AddSeconds(-40), 0, block, null)], []), default);

    private Task ProbeAsync(Node from, bool down)
        => _syncService.ReportStatusAsync(from.AgentId, from.Thumb, new SyncStatusReport(_group.Id,
            from == _sql02 ? [new ReplicaStatusReport("LabDb", "RESTORING", 900m, Now.AddSeconds(-40), 0, null, null)] : [], [],
            Probe: new PrimaryProbeReport(down, down ? 3 : 0, _clock.UtcNow)), default);

    private async Task PrimaryDownAsync()
    {
        await ProbeAsync(_sql02, true);
        await ProbeAsync(_witness, true);
    }

    private CreateFailoverRequest Unplanned() => new(_group.Id, _sql02.ServerId, false, "ProviderPowerOff", "VPS desligada no painel do provedor", null);

    private AgentCommand Command(AgentCommandType type) => _commands.Commands.Single(c => c.CommandType == type && c.Target!.StartsWith("failover/"));

    private void Finish(AgentCommand c, string result = "ok", bool ok = true)
    {
        c.MarkDispatched(_clock.UtcNow);
        c.MarkRunning(_clock.UtcNow);
        if (ok) c.Complete(result, _clock.UtcNow); else c.Fail(result, _clock.UtcNow);
    }

    private async Task<FailoverDto> ApprovedAndRunningAsync(CreateFailoverRequest req)
    {
        var op = await _sut.RequestFailoverAsync(req, Dba, default);
        await _sut.ApproveAsync(op.Id, Approver, default);
        return await _sut.ExecuteAsync(op.Id, Dba, default);
    }

    [Fact, Trait("Req", "RF107")]
    public async Task Quorum_counts_bim_secondary_and_witness()
    {
        await SetupAsync();
        var q = await _sut.GetQuorumAsync(_group.Id, default);
        Assert.True(q.Configured);
        Assert.False(q.Reached);
        Assert.Equal(2, q.Required);
        Assert.Equal(["Bim", "Secondary", "Witness"], q.Voters.Select(v => v.Kind).Order());

        await PrimaryDownAsync();
        q = await _sut.GetQuorumAsync(_group.Id, default);
        Assert.True(q.Reached);
        Assert.Equal(2, q.Votes);
    }

    [Fact, Trait("Req", "RF100")]
    public async Task Bim_votes_when_the_primary_agent_stops_sending_heartbeats()
    {
        await SetupAsync();
        await ProbeAsync(_witness, true);
        _clock.UtcNow = Now.AddSeconds(31);
        Heartbeat(_sql02, _witness);

        var q = await _sut.GetQuorumAsync(_group.Id, default);
        Assert.True(q.Reached);
        Assert.True(q.Voters.Single(v => v.Kind == "Bim").PrimaryUnavailable);
    }

    [Fact, Trait("Req", "CT014")]
    public async Task Without_quorum_the_failover_is_blocked_and_audited()
    {
        await SetupAsync();
        await ProbeAsync(_witness, true); // só um voto

        var ex = await Assert.ThrowsAsync<ConflictException>(() => _sut.RequestFailoverAsync(Unplanned(), Dba, default));
        Assert.Contains("quórum", ex.Message);
        Assert.Empty(_failovers.Operations);
        Assert.Contains(_audit.Entries, e => e.Action == "failover.blocked" && e.Result == "Failed");
    }

    [Fact, Trait("Req", "CT014")]
    public async Task Fewer_than_three_voters_never_reach_quorum()
    {
        await SetupAsync(witness: false);
        await ProbeAsync(_sql02, true);
        var q = await _sut.GetQuorumAsync(_group.Id, default);
        Assert.False(q.Configured);
        Assert.False(q.Reached);
    }

    [Fact, Trait("Req", "CT015")]
    public async Task Fencing_by_heartbeat_or_without_evidence_is_refused()
    {
        await SetupAsync();
        await PrimaryDownAsync();
        await Assert.ThrowsAsync<DomainException>(() => _sut.RequestFailoverAsync(Unplanned() with { FencingMethod = "HeartbeatLoss" }, Dba, default));
        await Assert.ThrowsAsync<DomainException>(() => _sut.RequestFailoverAsync(Unplanned() with { FencingMethod = null }, Dba, default));
        await Assert.ThrowsAsync<DomainException>(() => _sut.RequestFailoverAsync(Unplanned() with { FencingEvidence = "ok" }, Dba, default));
    }

    [Fact, Trait("Req", "RF104")]
    public async Task Broken_replica_blocks_the_failover()
    {
        await SetupAsync();
        await PrimaryDownAsync();
        await ReplicaAsync(block: ReplicaBlockReasons.MissingLog);

        var v = await _sut.ValidateAsync(new ValidateFailoverRequest(_group.Id, _sql02.ServerId), default);
        Assert.False(v.Allowed);
        Assert.Contains(v.Reasons, r => r.Contains("réplica"));
    }

    [Fact, Trait("Req", "US004")]
    public async Task Validation_shows_potential_data_loss()
    {
        await SetupAsync();
        await PrimaryDownAsync();
        var v = await _sut.ValidateAsync(new ValidateFailoverRequest(_group.Id, _sql02.ServerId), default);
        Assert.True(v.Allowed, string.Join(",", v.Reasons));
        Assert.Equal(Now.AddSeconds(-40), v.RecoveryPoint);
        Assert.Equal(30, v.PotentialLossSeconds);
    }

    [Fact, Trait("Req", "RF103")]
    public async Task Requester_cannot_approve_and_execution_needs_approval()
    {
        await SetupAsync();
        await PrimaryDownAsync();
        var op = await _sut.RequestFailoverAsync(Unplanned(), Dba, default);
        Assert.Equal("AwaitingApproval", op.Status);

        await Assert.ThrowsAsync<DomainException>(() => _sut.ExecuteAsync(op.Id, Dba, default));
        await Assert.ThrowsAsync<DomainException>(() => _sut.ApproveAsync(op.Id, Dba with { Roles = ["SuperAdmin"] }, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.ApproveAsync(op.Id, Approver with { Roles = ["DatabaseAdmin"] }, default));

        var approved = await _sut.ApproveAsync(op.Id, Approver, default);
        Assert.Equal(Approver.Name, approved.ApprovedBy);
        Assert.Contains(_audit.Entries, e => e.Action == "failover.approve");
        await Assert.ThrowsAsync<ConflictException>(() => _sut.RequestFailoverAsync(Unplanned(), Dba, default)); // um por vez
    }

    [Fact, Trait("Req", "CT016")]
    public async Task Authorized_failover_promotes_the_secondary_step_by_step()
    {
        await SetupAsync();
        await PrimaryDownAsync();
        var op = await ApprovedAndRunningAsync(Unplanned());

        Assert.True(await _sut.AdvanceAsync(op.Id, default));
        var apply = Command(AgentCommandType.RestoreLog);
        Assert.Equal(_sql02.AgentId, apply.AgentId);
        Assert.False(await _sut.AdvanceAsync(op.Id, default)); // aguardando o agente

        Finish(apply, """{"LabDb":{"lsn":"950","recoveryPoint":"2026-12-09T11:59:35+00:00"}}""");
        await _sut.AdvanceAsync(op.Id, default);

        var g = _sync.Groups.Single();
        Assert.Equal(2, g.Generation); // geração antes do RECOVERY
        Assert.Equal(MemberRole.Fenced, g.MemberFor(_sql01.ServerId)!.Role);
        Assert.Equal(MemberRole.Primary, g.MemberFor(_sql02.ServerId)!.Role);
        var promote = Command(AgentCommandType.PromoteReplica);
        Assert.Equal(op.Id, promote.ApprovalId);

        Finish(promote);
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.ValidatePrimary), "LabDb ONLINE READ_WRITE");
        _clock.UtcNow = Now.AddMinutes(2);
        await _sut.AdvanceAsync(op.Id, default);

        var done = (await _sut.GetAsync(op.Id, default))!;
        Assert.Equal("Succeeded", done.Status);
        Assert.All(done.Steps, s => Assert.Equal("Completed", s.Status));
        Assert.Equal(15, done.ObservedRpoSeconds); // último backup em −10 s, réplica alcançou −25 s
        Assert.Equal(120, done.ObservedRtoSeconds);
        Assert.Contains("sql02:1433", done.Steps.Single(s => s.Type == "UpdateRouting").Detail);
        Assert.Equal("sql02:1433", (await _syncService.GetGroupAsync(_group.Id, default))!.WriteEndpoint);
        Assert.Contains(_audit.Entries, e => e.Action == "failover.succeeded");
    }

    [Fact, Trait("Req", "CT024")]
    public async Task Restarting_the_orchestrator_after_promotion_does_not_promote_again()
    {
        await SetupAsync();
        await PrimaryDownAsync();
        var op = await ApprovedAndRunningAsync(Unplanned());
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.RestoreLog), "{}");
        await _sut.AdvanceAsync(op.Id, default);
        Assert.Equal(2, _sync.Groups.Single().Generation);

        _sut = NewService(); // API reiniciada
        await _sut.AdvanceAsync(op.Id, default);
        await _sut.AdvanceAsync(op.Id, default);

        Assert.Equal(2, _sync.Groups.Single().Generation);
        Assert.Single(_commands.Commands, c => c.CommandType == AgentCommandType.PromoteReplica);
    }

    [Fact, Trait("Req", "RF112")]
    public async Task A_failed_step_blocks_and_resume_sends_a_new_command()
    {
        await SetupAsync();
        await PrimaryDownAsync();
        var op = await ApprovedAndRunningAsync(Unplanned());
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.RestoreLog), "disco cheio", ok: false);
        await _sut.AdvanceAsync(op.Id, default);

        var blocked = (await _sut.GetAsync(op.Id, default))!;
        Assert.Equal("Blocked", blocked.Status);
        Assert.Equal("disco cheio", blocked.Steps.Single(s => s.Type == "ApplyRemainingLogs").Error);
        Assert.Equal(1, _sync.Groups.Single().Generation);

        await _sut.ResumeAsync(op.Id, Dba, default);
        await _sut.AdvanceAsync(op.Id, default);
        Assert.Equal(2, _commands.Commands.Count(c => c.CommandType == AgentCommandType.RestoreLog));
        Assert.Contains(_audit.Entries, e => e.Action == "failover.resume");
    }

    [Fact, Trait("Req", "CT013")]
    public async Task Former_primary_gets_the_fenced_role_and_witness_gets_its_role()
    {
        await SetupAsync();
        await PrimaryDownAsync();
        var op = await ApprovedAndRunningAsync(Unplanned());
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.RestoreLog), "{}");
        await _sut.AdvanceAsync(op.Id, default);

        var old = Assert.Single(await _syncService.GetAssignmentsAsync(_sql01.AgentId, _sql01.Thumb, default));
        Assert.Equal("Fenced", old.Role);
        Assert.Equal(2, old.Generation);
        Assert.Empty(old.Destinations);
        var w = Assert.Single(await _syncService.GetAssignmentsAsync(_witness.AgentId, _witness.Thumb, default));
        Assert.Equal("Witness", w.Role);
        Assert.Equal("sql02:1433", w.PrimaryEndpoint);
    }

    [Fact, Trait("Req", "RF111")]
    public async Task Planned_switchover_uses_tail_log_and_keeps_the_former_primary_as_secondary()
    {
        await SetupAsync();
        var op = await ApprovedAndRunningAsync(new CreateFailoverRequest(_group.Id, _sql02.ServerId, true, null, null, "/ship/sql01"));
        await _sut.AdvanceAsync(op.Id, default);

        var fence = Command(AgentCommandType.FenceServer);
        Assert.Equal(_sql01.AgentId, fence.AgentId);
        Assert.Contains("/ship/sql02", fence.Payload);
        Finish(fence, """{"LabDb":"1200"}""");
        await _sut.AdvanceAsync(op.Id, default);

        var apply = Command(AgentCommandType.RestoreLog);
        Assert.Contains("\"requiredLsns\":{\"LabDb\":\"1200\"}", apply.Payload);
        Finish(apply, """{"LabDb":{"lsn":"1200","recoveryPoint":"2026-12-09T12:00:00+00:00"}}""");
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.PromoteReplica));
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.ValidatePrimary));
        await _sut.AdvanceAsync(op.Id, default);

        var done = (await _sut.GetAsync(op.Id, default))!;
        Assert.Equal("Succeeded", done.Status);
        Assert.Equal(0, done.ObservedRpoSeconds);
        var g = _sync.Groups.Single();
        Assert.Equal(MemberRole.Secondary, g.MemberFor(_sql01.ServerId)!.Role);
        Assert.Equal("/ship/sql01", g.MemberFor(_sql01.ServerId)!.ShippingPath);
        var primaryAssignment = Assert.Single(await _syncService.GetAssignmentsAsync(_sql02.AgentId, _sql02.Thumb, default));
        Assert.Equal(["/ship/sql01"], primaryAssignment.Destinations);
    }

    [Fact, Trait("Req", "RF085")]
    public async Task Planned_switchover_in_direct_mode_ships_to_the_target_agent_and_keeps_the_former_primary()
    {
        await SetupAsync();
        await _sut.ConfigureAsync(_group.Id, new FailoverSettingsRequest(
            [new MemberEndpointRequest(_sql01.ServerId, "sql01:1433", "agent01:8444"), new MemberEndpointRequest(_sql02.ServerId, "sql02:1433", "agent02:8444")],
            [_witness.ServerId]), Dba, default);
        var op = await ApprovedAndRunningAsync(new CreateFailoverRequest(_group.Id, _sql02.ServerId, true, null, null, null));
        await _sut.AdvanceAsync(op.Id, default);

        var fence = Command(AgentCommandType.FenceServer);
        Assert.Contains("agent02:8444", fence.Payload);
        Assert.Contains(_sql02.Thumb, fence.Payload);
        Finish(fence, """{"LabDb":"1200"}""");
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.RestoreLog), """{"LabDb":{"lsn":"1200","recoveryPoint":"2026-12-09T12:00:00+00:00"}}""");
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.PromoteReplica));
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.ValidatePrimary));
        await _sut.AdvanceAsync(op.Id, default);

        Assert.Equal("Succeeded", (await _sut.GetAsync(op.Id, default))!.Status);
        var former = _sync.Groups.Single().MemberFor(_sql01.ServerId)!;
        Assert.Equal(MemberRole.Secondary, former.Role);
        Assert.Null(former.ShippingPath);
        var target = Assert.Single(Assert.Single(await _syncService.GetAssignmentsAsync(_sql02.AgentId, _sql02.Thumb, default)).Targets!);
        Assert.Equal("agent01:8444", target.AgentEndpoint);
        Assert.Equal(_sql01.Thumb, target.PeerThumbprint);
    }

    [Fact, Trait("Req", "RF111")]
    public async Task Planned_switchover_requires_the_primary_online()
    {
        await SetupAsync();
        _clock.UtcNow = Now.AddSeconds(40);
        Heartbeat(_sql02, _witness);
        await ReplicaAsync();
        var ex = await Assert.ThrowsAsync<ConflictException>(() => _sut.RequestFailoverAsync(new CreateFailoverRequest(_group.Id, _sql02.ServerId, true, null, null, "/ship/sql01"), Dba, default));
        Assert.Contains("primário no ar", ex.Message);
    }

    [Fact, Trait("Req", "CT017")]
    public async Task Rebuild_preserves_the_former_primary_and_reestablishes_sync()
    {
        await Authorized_failover_promotes_the_secondary_step_by_step();
        Heartbeat(_sql01, _sql02, _witness);
        await Assert.ThrowsAsync<ConflictException>(() => _sut.RequestRebuildAsync(new CreateFailbackRequest(_group.Id, _sql02.ServerId, "/ship/x"), Dba, default));

        var op = await _sut.RequestRebuildAsync(new CreateFailbackRequest(_group.Id, _sql01.ServerId, "/ship/sql01"), Dba, default);
        await _sut.ApproveAsync(op.Id, Approver, default);
        await _sut.ExecuteAsync(op.Id, Dba, default);
        await _sut.AdvanceAsync(op.Id, default);

        var preserve = Command(AgentCommandType.RebuildReplica);
        Assert.Equal(_sql01.AgentId, preserve.AgentId);
        Finish(preserve, "LabDb preservado em preserved/LabDb_gen1.bak");
        await _sut.AdvanceAsync(op.Id, default);

        var g = _sync.Groups.Single();
        Assert.Equal(MemberRole.Secondary, g.MemberFor(_sql01.ServerId)!.Role);
        var full = _commands.Commands.Single(c => c.CommandType == AgentCommandType.BackupFull && c.Target!.StartsWith("failover/"));
        Assert.Equal(_sql02.AgentId, full.AgentId);
        Finish(full);
        await _sut.AdvanceAsync(op.Id, default);
        Assert.Equal("ValidateSynchronization", (await _sut.GetAsync(op.Id, default))!.NextStep);

        _clock.UtcNow = _clock.UtcNow.AddSeconds(20);
        await _syncService.ReportStatusAsync(_sql01.AgentId, _sql01.Thumb, new SyncStatusReport(_group.Id,
            [new ReplicaStatusReport("LabDb", "RESTORING", 1300m, _clock.UtcNow.AddSeconds(-5), 0, null, null)], []), default);
        await _sut.AdvanceAsync(op.Id, default);

        Assert.Equal("Succeeded", (await _sut.GetAsync(op.Id, default))!.Status);
        Assert.Contains(_audit.Entries, e => e.Action == "failback.request");
    }

    private async Task<Guid> RebuildUntilValidationAsync()
    {
        await Authorized_failover_promotes_the_secondary_step_by_step();
        Heartbeat(_sql01, _sql02, _witness);
        var op = await _sut.RequestRebuildAsync(new CreateFailbackRequest(_group.Id, _sql01.ServerId, "/ship/sql01"), Dba, default);
        await _sut.ApproveAsync(op.Id, Approver, default);
        await _sut.ExecuteAsync(op.Id, Dba, default);
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.RebuildReplica), "ok");
        await _sut.AdvanceAsync(op.Id, default);
        Finish(_commands.Commands.Single(c => c.CommandType == AgentCommandType.BackupFull && c.Target!.StartsWith("failover/")));
        await _sut.AdvanceAsync(op.Id, default);
        return op.Id;
    }

    private async Task ReportReplicaAsync(decimal lsn, string? block)
    {
        await _syncService.ReportStatusAsync(_sql01.AgentId, _sql01.Thumb, new SyncStatusReport(_group.Id,
            [new ReplicaStatusReport("LabDb", "RESTORING", lsn, _clock.UtcNow.AddSeconds(-5), 3, block, null)], []), default);
    }

    [Fact, Trait("Req", "RF110")]
    public async Task Rebuild_blocks_when_the_new_replica_chain_stays_broken()
    {
        var id = await RebuildUntilValidationAsync();

        _clock.UtcNow = _clock.UtcNow.AddSeconds(20);
        await ReportReplicaAsync(900m, "MissingLog");
        await _sut.AdvanceAsync(id, default);
        Assert.Equal("Running", (await _sut.GetAsync(id, default))!.Status); // o agente ainda pode receber o completo novo

        _clock.UtcNow = _clock.UtcNow.AddMinutes(3);
        await ReportReplicaAsync(900m, "MissingLog");
        await _sut.AdvanceAsync(id, default);

        var result = (await _sut.GetAsync(id, default))!;
        Assert.Equal("Blocked", result.Status);
        Assert.Contains("MissingLog", result.Steps.Single(s => s.Type == "ValidateSynchronization").Error);
    }

    [Fact, Trait("Req", "RF110"), Trait("CT", "CT017")]
    public async Task Rebuild_waits_while_the_replica_heals_from_the_new_full_backup()
    {
        // Sprint 8 (suíte de desastre): a réplica começou por um completo antigo que chegou antes do novo e ficou
        // MissingLog por alguns segundos; quando o completo da reconstrução chega, o agente reinicializa por ele.
        var id = await RebuildUntilValidationAsync();

        _clock.UtcNow = _clock.UtcNow.AddSeconds(5);
        await ReportReplicaAsync(900m, "MissingLog");
        await _sut.AdvanceAsync(id, default);
        _clock.UtcNow = _clock.UtcNow.AddSeconds(15);
        await ReportReplicaAsync(1500m, null);
        await _sut.AdvanceAsync(id, default);

        Assert.Equal("Succeeded", (await _sut.GetAsync(id, default))!.Status);
    }
}
