using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Application.Sync;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Contracts.Sync;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;

namespace Bonomi.BIM.UnitTests.Application;

[Trait("Req", "RF079")]
public class SyncServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly Actor Dba = new("dba@bonomi", "10.0.0.7");

    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _servers = new();
    private readonly InMemoryDatabaseRepository _dbs = new();
    private readonly InMemoryAgentCommandRepository _commands = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly InMemorySyncRepository _sync = new();
    private readonly ServerService _serverService;
    private readonly DatabaseService _databases;
    private readonly SyncService _sut;

    public SyncServiceTests()
    {
        _serverService = new ServerService(_servers, _audit, _clock, new FakeCertificateAuthority(), _commands, _notifier);
        _databases = new DatabaseService(_servers, _dbs, _commands, _audit, _clock, _notifier);
        _sut = new SyncService(_servers, _dbs, _sync, _commands, _audit, _clock, _notifier);
    }

    private sealed record Node(Guid ServerId, Guid AgentId, string Thumb);

    private async Task<Node> AgentAsync(string name, params DatabaseReport[] dbs)
    {
        var reg = await _serverService.RegisterAsync(new CreateServerRequest(name, null, "10.8.0." + (_servers.Servers.Count + 20), null, Guid.NewGuid(), null, null, null), Dba, default);
        var en = await _serverService.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.5.0", "CSR"), "ip", default);
        var node = new Node(reg.Server.Id, en.AgentId, _servers.Servers.Single(s => s.Id == reg.Server.Id).Agent!.CertificateThumbprint!);
        if (dbs.Length > 0) await _databases.ReportDatabasesAsync(node.AgentId, node.Thumb, dbs, default);
        return node;
    }

    private static DatabaseReport Db(string name, string recovery = "FULL", string state = "ONLINE", string version = "16.0.4135.4")
        => new("MSSQLSERVER", version, "Express Edition (64-bit)", 4, name, state, recovery, 1_000_000, 300_000, 50_000, 1);

    private async Task<(Node Primary, Node Secondary, SyncGroupDto Group)> GroupAsync(params string[] databases)
    {
        var primary = await AgentAsync("SQL-01", Db("FiadoDigital"), Db("Relatorios"), Db("Simples", recovery: "SIMPLE"));
        var secondary = await AgentAsync("SQL-02");
        var group = await _sut.CreateGroupAsync(Request(primary.ServerId, secondary.ServerId, databases.Length == 0 ? ["FiadoDigital"] : databases), Dba, default);
        return (primary, secondary, group);
    }

    private static CreateSyncGroupRequest Request(Guid primary, Guid secondary, string[] databases)
        => new("SQL-FIADO-01", primary, databases, [new SyncSecondaryRequest(secondary, @"\\SQL-02\bim-inbox")]);

    [Fact, Trait("Req", "RF083")]
    public async Task Creating_a_group_queues_the_initial_full_backups_and_audits()
    {
        var (primary, _, group) = await GroupAsync("FiadoDigital", "Relatorios");

        Assert.Equal("Initializing", group.State);
        Assert.Equal(2, group.Replicas.Count);
        Assert.All(group.Replicas, r => Assert.Equal("Initializing", r.State));
        var cmds = _commands.Commands.Where(c => c.CommandType == AgentCommandType.BackupFull).ToList();
        Assert.Equal(2, cmds.Count);
        Assert.All(cmds, c => Assert.Equal(primary.AgentId, c.AgentId));
        Assert.Contains(cmds, c => c.Payload.Contains("\"FiadoDigital\""));
        Assert.Contains(_audit.Entries, e => e.Action == "sync.group.create" && e.Actor == Dba.Name);
        Assert.Contains($"sync:{group.Id}", _notifier.Events);
    }

    [Fact]
    public async Task Database_must_exist_on_primary()
    {
        var primary = await AgentAsync("SQL-01", Db("FiadoDigital"));
        var secondary = await AgentAsync("SQL-02");
        var ex = await Assert.ThrowsAsync<DomainException>(() => _sut.CreateGroupAsync(Request(primary.ServerId, secondary.ServerId, ["NaoExiste"]), Dba, default));
        Assert.Contains("NaoExiste", ex.Message);
    }

    [Fact, Trait("Req", "RF084")]
    public async Task Database_must_be_in_full_recovery()
    {
        var primary = await AgentAsync("SQL-01", Db("Simples", recovery: "SIMPLE"));
        var secondary = await AgentAsync("SQL-02");
        await Assert.ThrowsAsync<DomainException>(() => _sut.CreateGroupAsync(Request(primary.ServerId, secondary.ServerId, ["Simples"]), Dba, default));
    }

    [Fact]
    public async Task Secondary_must_exist()
    {
        var primary = await AgentAsync("SQL-01", Db("FiadoDigital"));
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.CreateGroupAsync(Request(primary.ServerId, Guid.NewGuid(), ["FiadoDigital"]), Dba, default));
    }

    [Fact]
    public async Task Secondary_with_older_sql_version_is_rejected()
    {
        var primary = await AgentAsync("SQL-01", Db("FiadoDigital", version: "16.0.4135.4"));
        var secondary = await AgentAsync("SQL-02", Db("Outro", version: "15.0.2000.5"));
        var ex = await Assert.ThrowsAsync<DomainException>(() => _sut.CreateGroupAsync(Request(primary.ServerId, secondary.ServerId, ["FiadoDigital"]), Dba, default));
        Assert.Contains("versão", ex.Message);
    }

    [Fact, Trait("Req", "RF097")]
    public async Task Database_already_existing_online_on_secondary_is_rejected()
    {
        var primary = await AgentAsync("SQL-01", Db("FiadoDigital"));
        var secondary = await AgentAsync("SQL-02", Db("FiadoDigital"));
        await Assert.ThrowsAsync<ConflictException>(() => _sut.CreateGroupAsync(Request(primary.ServerId, secondary.ServerId, ["FiadoDigital"]), Dba, default));
    }

    [Fact]
    public async Task Same_database_cannot_be_in_two_groups()
    {
        var (primary, secondary, _) = await GroupAsync();
        await Assert.ThrowsAsync<ConflictException>(() => _sut.CreateGroupAsync(Request(primary.ServerId, secondary.ServerId, ["FiadoDigital"]), Dba, default));
    }

    [Fact, Trait("Req", "RF098")]
    public async Task Assignments_tell_each_agent_its_role()
    {
        var (primary, secondary, group) = await GroupAsync("FiadoDigital", "Relatorios");

        var p = Assert.Single(await _sut.GetAssignmentsAsync(primary.AgentId, primary.Thumb, default));
        Assert.Equal("Primary", p.Role);
        Assert.Equal(group.Id, p.GroupId);
        Assert.Equal([@"\\SQL-02\bim-inbox"], p.Destinations);
        Assert.Equal(["FiadoDigital", "Relatorios"], p.Databases);

        var s = Assert.Single(await _sut.GetAssignmentsAsync(secondary.AgentId, secondary.Thumb, default));
        Assert.Equal("Secondary", s.Role);
        Assert.Empty(s.Destinations);
        Assert.False(s.IsPaused);
    }

    [Fact, Trait("Req", "RF085")]
    public async Task Direct_shipping_pins_both_agents_certificates()
    {
        // SDD §23: o primário recebe o endpoint e o thumbprint do receptor; o secundário, quem pode enviar.
        var primary = await AgentAsync("SQL-01", Db("FiadoDigital"));
        var secondary = await AgentAsync("SQL-02");
        var group = await _sut.CreateGroupAsync(new CreateSyncGroupRequest("G", primary.ServerId, ["FiadoDigital"],
            [new SyncSecondaryRequest(secondary.ServerId, "", "agent02:8444")]), Dba, default);

        var p = Assert.Single(await _sut.GetAssignmentsAsync(primary.AgentId, primary.Thumb, default));
        var t = Assert.Single(p.Targets!);
        Assert.Equal(secondary.ServerId, t.ServerId);
        Assert.Equal("agent02:8444", t.AgentEndpoint);
        Assert.Equal(secondary.AgentId, t.PeerAgentId);
        Assert.Equal(secondary.Thumb, t.PeerThumbprint);
        Assert.Empty(p.Destinations); // nada pela pasta compartilhada

        var s = Assert.Single(await _sut.GetAssignmentsAsync(secondary.AgentId, secondary.Thumb, default));
        var sender = Assert.Single(s.AllowedSenders!);
        Assert.Equal(primary.AgentId, sender.AgentId);
        Assert.Equal(primary.Thumb, sender.Thumbprint);

        var dto = (await _sut.GetGroupAsync(group.Id, default))!;
        Assert.Equal("agent02:8444", dto.Members!.Single(m => m.ServerId == secondary.ServerId).AgentEndpoint);
    }

    [Fact]
    public async Task Changing_shipping_to_direct_is_audited()
    {
        var (_, secondary, group) = await GroupAsync();
        var member = group.Members!.Single(m => m.ServerId == secondary.ServerId);
        await _sut.ChangeShippingPathAsync(group.Id, member.MemberId, new ChangeShippingPathRequest("", "agent02:8444"), Dba, default);
        var entry = Assert.Single(_audit.Entries, e => e.Action == "sync.group.shipping-path");
        Assert.Contains("agent02:8444", entry.Details);
    }

    [Fact] // SDD §35, D70: terceira réplica (Malta) sem refazer a do SRV-2.
    public async Task A_secondary_is_added_to_an_existing_group_without_touching_the_others()
    {
        var (primary, secondary, group) = await GroupAsync();
        var third = await AgentAsync("SQL-03");
        var fullsBefore = _commands.Commands.Count(c => c.CommandType == AgentCommandType.BackupFull);

        var dto = await _sut.AddSecondaryAsync(group.Id, new SyncSecondaryRequest(third.ServerId, "", "agent03:8444"), Dba, default);

        Assert.Equal(3, dto.Members!.Count);
        Assert.Equal(2, dto.Members.Count(m => m.Role == "Secondary"));
        Assert.Equal("agent03:8444", dto.Members.Single(m => m.ServerId == third.ServerId).AgentEndpoint);
        Assert.Equal(group.Generation, dto.Generation);
        var p = Assert.Single(await _sut.GetAssignmentsAsync(primary.AgentId, primary.Thumb, default));
        Assert.Equal([@"\\SQL-02\bim-inbox"], p.Destinations);
        Assert.Equal(2, p.Targets!.Count);
        Assert.Equal("agent03:8444", p.Targets.Single(x => x.ServerId == third.ServerId).AgentEndpoint);
        var t = Assert.Single(await _sut.GetAssignmentsAsync(third.AgentId, third.Thumb, default));
        Assert.Equal("Secondary", t.Role);
        Assert.Equal(primary.AgentId, Assert.Single(t.AllowedSenders!).AgentId);
        Assert.Single(await _sut.GetAssignmentsAsync(secondary.AgentId, secondary.Thumb, default));
        // O novo membro começa pelos completos que o primário já envia: nenhum backup extra.
        Assert.Equal(fullsBefore, _commands.Commands.Count(c => c.CommandType == AgentCommandType.BackupFull));
        Assert.Contains(_audit.Entries, e => e.Action == "sync.group.add-secondary" && e.Details!.Contains("SQL-03"));
        Assert.Contains($"sync:{group.Id}", _notifier.Events);
    }

    [Fact]
    public async Task Adding_a_secondary_checks_the_same_rules_as_creating_the_group()
    {
        var (primary, secondary, group) = await GroupAsync();
        var older = await AgentAsync("SQL-OLD", Db("Outro", version: "14.0.1000.169"));
        var busy = await AgentAsync("SQL-BUSY", Db("FiadoDigital"));
        var restoring = await AgentAsync("SQL-OK", Db("FiadoDigital", state: "RESTORING"));

        await Assert.ThrowsAsync<DomainException>(() => _sut.AddSecondaryAsync(group.Id, new SyncSecondaryRequest(secondary.ServerId, "", "a:8444"), Dba, default));
        await Assert.ThrowsAsync<DomainException>(() => _sut.AddSecondaryAsync(group.Id, new SyncSecondaryRequest(primary.ServerId, "", "a:8444"), Dba, default));
        await Assert.ThrowsAsync<DomainException>(() => _sut.AddSecondaryAsync(group.Id, new SyncSecondaryRequest(older.ServerId, "", "a:8444"), Dba, default));
        await Assert.ThrowsAsync<ConflictException>(() => _sut.AddSecondaryAsync(group.Id, new SyncSecondaryRequest(busy.ServerId, "", "a:8444"), Dba, default));
        await Assert.ThrowsAsync<DomainException>(() => _sut.AddSecondaryAsync(group.Id, new SyncSecondaryRequest(restoring.ServerId, "", ""), Dba, default));
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.AddSecondaryAsync(Guid.NewGuid(), new SyncSecondaryRequest(restoring.ServerId, "", "a:8444"), Dba, default));

        var ok = await _sut.AddSecondaryAsync(group.Id, new SyncSecondaryRequest(restoring.ServerId, "", "a:8444"), Dba, default);
        Assert.Equal(3, ok.Members!.Count);
    }

    [Fact, Trait("Req", "CT022")]
    public async Task Assignments_require_the_agent_certificate()
    {
        var (primary, _, _) = await GroupAsync();
        await Assert.ThrowsAsync<UnauthorizedAgentException>(() => _sut.GetAssignmentsAsync(primary.AgentId, "OUTRO", default));
    }

    private static SyncStatusReport Status(Guid groupId, decimal? lsn = 500, int lagSeconds = 10, string? block = null, params SyncOperationReport[] ops)
        => new(groupId, [new ReplicaStatusReport("FiadoDigital", "RESTORING", lsn, lsn is null ? null : Now.AddSeconds(-lagSeconds), 0, block, null)], ops);

    private static SyncOperationReport Restored(Guid uuid, string file = "f.trn")
        => new("FiadoDigital", "Restore", file, uuid, 100, 200, true, null, Now.AddSeconds(-5));

    [Fact, Trait("Req", "RF089")]
    public async Task Secondary_report_updates_lag_and_recovery_point()
    {
        var (_, secondary, group) = await GroupAsync();

        await _sut.ReportStatusAsync(secondary.AgentId, secondary.Thumb, Status(group.Id, lagSeconds: 12, ops: Restored(Guid.NewGuid())), default);

        var g = (await _sut.GetGroupAsync(group.Id, default))!;
        var r = Assert.Single(g.Replicas);
        Assert.Equal("Healthy", r.State);
        Assert.Equal(12, r.LagSeconds);
        Assert.Equal("500", r.RestoredLsn);
        Assert.Equal("Healthy", g.State);
        Assert.Equal(12, g.MaxLagSeconds);
        Assert.Equal(Now.AddSeconds(-12), g.LastSuccessfulRestoreAt);
        Assert.Contains($"sync:{group.Id}", _notifier.Events);
    }

    [Fact, Trait("CT", "CT010")]
    public async Task Repeated_operation_reports_are_not_duplicated()
    {
        var (_, secondary, group) = await GroupAsync();
        var uuid = Guid.NewGuid();

        await _sut.ReportStatusAsync(secondary.AgentId, secondary.Thumb, Status(group.Id, ops: Restored(uuid)), default);
        await _sut.ReportStatusAsync(secondary.AgentId, secondary.Thumb, Status(group.Id, ops: Restored(uuid)), default);

        Assert.Single(await _sut.ListOperationsAsync(group.Id, 50, default));
    }

    [Fact, Trait("CT", "CT008")]
    public async Task Rejected_file_is_audited()
    {
        var (_, secondary, group) = await GroupAsync();
        var rejected = new SyncOperationReport("FiadoDigital", "Rejected", "f.trn", null, null, null, false, "SHA-256 divergente", Now);

        await _sut.ReportStatusAsync(secondary.AgentId, secondary.Thumb, Status(group.Id, ops: rejected), default);

        var op = Assert.Single(await _sut.ListOperationsAsync(group.Id, 50, default));
        Assert.False(op.Succeeded);
        Assert.Equal("SQL-02", op.ServerName);
        Assert.Contains(_audit.Entries, e => e.Action == "sync.file.rejected" && e.Result == "Failed");
    }

    [Fact, Trait("CT", "CT009")]
    public async Task Broken_chain_turns_critical_and_is_audited_once()
    {
        var (_, secondary, group) = await GroupAsync();

        await _sut.ReportStatusAsync(secondary.AgentId, secondary.Thumb, Status(group.Id, block: "MissingLog"), default);
        await _sut.ReportStatusAsync(secondary.AgentId, secondary.Thumb, Status(group.Id, block: "MissingLog"), default);

        Assert.Equal("Critical", (await _sut.GetGroupAsync(group.Id, default))!.State);
        Assert.Single(_audit.Entries, e => e.Action == "sync.chain.blocked");
    }

    [Fact]
    public async Task Primary_report_never_records_replica_status()
    {
        var (primary, _, group) = await GroupAsync();
        await _sut.ReportStatusAsync(primary.AgentId, primary.Thumb, Status(group.Id), default);
        Assert.Empty(_sync.States);
    }

    [Fact]
    public async Task Server_outside_the_group_cannot_report()
    {
        var (_, _, group) = await GroupAsync();
        var other = await AgentAsync("SQL-09");
        await Assert.ThrowsAsync<ConflictException>(() => _sut.ReportStatusAsync(other.AgentId, other.Thumb, Status(group.Id), default));
    }

    [Fact]
    public async Task Unknown_databases_in_report_are_ignored()
    {
        var (_, secondary, group) = await GroupAsync();
        var report = new SyncStatusReport(group.Id, [new ReplicaStatusReport("Intruso", "RESTORING", 1, Now, 0, null, null)], []);
        await _sut.ReportStatusAsync(secondary.AgentId, secondary.Thumb, report, default);
        Assert.Empty(_sync.States);
    }

    [Fact, Trait("CT", "CT006")]
    public async Task Silent_secondary_becomes_disconnected()
    {
        var (_, secondary, group) = await GroupAsync();
        await _sut.ReportStatusAsync(secondary.AgentId, secondary.Thumb, Status(group.Id), default);

        _clock.UtcNow = Now.AddMinutes(5);

        Assert.Equal("Disconnected", (await _sut.GetGroupAsync(group.Id, default))!.State);
    }

    [Fact, Trait("Req", "RF092")]
    public async Task Pause_and_resume_reach_the_assignments_and_are_audited()
    {
        var (_, secondary, group) = await GroupAsync();

        await _sut.PauseAsync(group.Id, Dba, default);
        await _sut.PauseAsync(group.Id, Dba, default);
        Assert.True(Assert.Single(await _sut.GetAssignmentsAsync(secondary.AgentId, secondary.Thumb, default)).IsPaused);
        Assert.Equal("Paused", (await _sut.GetGroupAsync(group.Id, default))!.State);

        await _sut.ResumeAsync(group.Id, Dba, default);
        Assert.False(Assert.Single(await _sut.GetAssignmentsAsync(secondary.AgentId, secondary.Thumb, default)).IsPaused);

        Assert.Single(_audit.Entries, e => e.Action == "sync.pause");
        Assert.Single(_audit.Entries, e => e.Action == "sync.resume");
    }

    [Fact]
    public async Task Pause_of_unknown_group_is_not_found()
        => await Assert.ThrowsAsync<NotFoundException>(() => _sut.PauseAsync(Guid.NewGuid(), Dba, default));

    [Fact]
    public async Task Lists_groups_with_server_names()
    {
        var (_, _, group) = await GroupAsync();
        var g = Assert.Single(await _sut.ListGroupsAsync(default));
        Assert.Equal(group.Id, g.Id);
        Assert.Equal("SQL-01", g.PrimaryServerName);
        Assert.Equal("SQL-02", Assert.Single(g.Replicas).ServerName);
    }

    [Fact, Trait("Req", "RF079")]
    public async Task Changing_the_shipping_path_updates_assignments_and_audits()
    {
        var (primary, _, group) = await GroupAsync();
        var member = group.Members!.Single(m => m.Role == "Secondary");
        var dto = await _sut.ChangeShippingPathAsync(group.Id, member.MemberId, "/ship/sql02", Dba, default);

        Assert.Equal("/ship/sql02", dto.Members!.Single(m => m.MemberId == member.MemberId).ShippingPath);
        var p = Assert.Single(await _sut.GetAssignmentsAsync(primary.AgentId, primary.Thumb, default));
        Assert.Equal(["/ship/sql02"], p.Destinations);
        var entry = Assert.Single(_audit.Entries, e => e.Action == "sync.group.shipping-path");
        Assert.Contains(@"\\SQL-02\bim-inbox", entry.Details);
        Assert.Contains("/ship/sql02", entry.Details);
    }

    [Fact, Trait("Req", "RF079")]
    public async Task Changing_the_path_of_an_unknown_group_is_not_found()
        => await Assert.ThrowsAsync<NotFoundException>(() => _sut.ChangeShippingPathAsync(Guid.NewGuid(), Guid.NewGuid(), "/x", Dba, default));

    [Fact, Trait("Req", "RF079")]
    public async Task Removing_a_group_stops_assignments_and_hides_it()
    {
        var (primary, secondary, group) = await GroupAsync();
        await _sut.RemoveGroupAsync(group.Id, "pasta errada", Dba, default);

        Assert.Empty(await _sut.ListGroupsAsync(default));
        Assert.Null(await _sut.GetGroupAsync(group.Id, default));
        Assert.Empty(await _sut.GetAssignmentsAsync(primary.AgentId, primary.Thumb, default));
        Assert.Empty(await _sut.GetAssignmentsAsync(secondary.AgentId, secondary.Thumb, default));
        Assert.Contains(_audit.Entries, e => e.Action == "sync.group.remove" && e.Details!.Contains("pasta errada"));

        // Os mesmos bancos podem entrar num grupo novo.
        await _sut.CreateGroupAsync(Request(primary.ServerId, secondary.ServerId, ["FiadoDigital"]), Dba, default);
    }

    [Fact, Trait("Req", "RF079")]
    public async Task Browsing_folders_queues_a_command_for_the_server_agent()
    {
        var node = await AgentAsync("SQL-01");
        var accepted = await _sut.RequestFolderBrowseAsync(node.ServerId, Dba, default);

        var cmd = Assert.Single(_commands.Commands, c => c.Id == accepted.OperationId);
        Assert.Equal(AgentCommandType.BrowseFolders, cmd.CommandType);
        Assert.Equal(node.AgentId, cmd.AgentId);
        Assert.True(cmd.ExpiresAt - Now <= TimeSpan.FromMinutes(5));
        Assert.Contains(_audit.Entries, e => e.Action == "sync.folders.browse");
    }

    [Fact, Trait("Req", "RF079")]
    public async Task Testing_a_path_queues_the_write_test_with_the_path()
    {
        var node = await AgentAsync("SQL-01");
        var accepted = await _sut.RequestShippingPathTestAsync(node.ServerId, " /ship/sql02 ", Dba, default);

        var cmd = Assert.Single(_commands.Commands, c => c.Id == accepted.OperationId);
        Assert.Equal(AgentCommandType.TestShippingPath, cmd.CommandType);
        Assert.Contains("\"/ship/sql02\"", cmd.Payload);
        await Assert.ThrowsAsync<DomainException>(() => _sut.RequestShippingPathTestAsync(node.ServerId, " ", Dba, default));
    }

    [Fact, Trait("Req", "RF079")]
    public async Task Browsing_needs_an_apt_agent()
    {
        var reg = await _serverService.RegisterAsync(new CreateServerRequest("SEM-AGENTE", null, "10.8.0.90", null, Guid.NewGuid(), null, null, null), Dba, default);
        await Assert.ThrowsAsync<ConflictException>(() => _sut.RequestFolderBrowseAsync(reg.Server.Id, Dba, default));
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.RequestFolderBrowseAsync(Guid.NewGuid(), Dba, default));
    }
}
