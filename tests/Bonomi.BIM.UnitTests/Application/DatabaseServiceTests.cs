using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Docker;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;

namespace Bonomi.BIM.UnitTests.Application;

[Trait("Req", "RF064")]
public class DatabaseServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly Actor Dba = new("dba@bonomi", "10.0.0.7");
    private static readonly Guid Fork = Guid.NewGuid();

    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _servers = new();
    private readonly InMemoryDatabaseRepository _dbs = new();
    private readonly InMemoryAgentCommandRepository _commands = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly ServerService _serverService;
    private readonly DatabaseService _sut;
    private readonly DockerService _docker;

    public DatabaseServiceTests()
    {
        _serverService = new ServerService(_servers, _audit, _clock, new FakeCertificateAuthority(), _commands, _notifier);
        _sut = new DatabaseService(_servers, _dbs, _commands, _audit, _clock, _notifier);
        _docker = new DockerService(_servers, new InMemoryDockerRepository(), _commands, _audit, _clock, _notifier);
    }

    private async Task<(Guid ServerId, Guid AgentId, string Thumb)> AgentAsync(string name = "SQL-01")
    {
        var reg = await _serverService.RegisterAsync(new CreateServerRequest(name, null, "10.8.0.21", null, Guid.NewGuid(), null, null, null), Dba, default);
        var en = await _serverService.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.3.0", "CSR"), "ip", default);
        return (reg.Server.Id, en.AgentId, _servers.Servers.Single(s => s.Id == reg.Server.Id).Agent!.CertificateThumbprint!);
    }

    private static DatabaseReport Db(string name, string recovery = "FULL", long data = 2L * 1024 * 1024 * 1024)
        => new("MSSQLSERVER", "16.0.4135.4", "Express Edition (64-bit)", 4, name, "ONLINE", recovery, data, 300_000_000, 50_000_000, 4);

    private static BackupReport Backup(string type, decimal first, decimal last, int minutes, Guid? command = null, bool ok = true)
        => ok
            ? new("MSSQLSERVER", "FiadoDigital", type, true, null, $"f_{last}.{(type == "Full" ? "bak" : "trn")}", $"/b/f_{last}", 4096, new string('d', 64),
                first, last, first, 0, Fork, Fork, Guid.NewGuid(), Now.AddMinutes(minutes), Now.AddMinutes(minutes).AddSeconds(2), command)
            : BackupReport.Failure("MSSQLSERVER", "FiadoDigital", type, "disco cheio", Now.AddMinutes(minutes), command);

    private async Task<(Guid ServerId, Guid AgentId, string Thumb, Guid DatabaseId)> WithDatabaseAsync(string recovery = "FULL")
    {
        var (serverId, agentId, thumb) = await AgentAsync();
        await _sut.ReportDatabasesAsync(agentId, thumb, [Db("FiadoDigital", recovery), Db("Outro")], default);
        return (serverId, agentId, thumb, _dbs.Databases.Single(d => d.Name == "FiadoDigital").Id);
    }

    [Fact, Trait("Req", "RF051")]
    public async Task Inventory_is_listed_with_express_usage_and_notifies()
    {
        var (serverId, _, _, _) = await WithDatabaseAsync();

        var list = await _sut.ListDatabasesAsync(serverId, default);

        Assert.Equal(["FiadoDigital", "Outro"], list.Select(d => d.Name));
        var fiado = list[0];
        Assert.Equal("SQL-01", fiado.ServerName);
        Assert.True(fiado.IsExpress);
        Assert.Equal(20, fiado.ExpressUsagePercent);
        Assert.Equal("Ok", fiado.ExpressLimitStatus);
        Assert.Equal("NoFullBackup", fiado.BackupChain.State);
        Assert.Contains($"databases:{serverId}", _notifier.Events);
    }

    [Fact, Trait("Req", "CT022")]
    public async Task Inventory_from_unknown_certificate_is_rejected()
    {
        var (_, agentId, _) = await AgentAsync();
        await Assert.ThrowsAsync<UnauthorizedAgentException>(() => _sut.ReportDatabasesAsync(agentId, "OUTRO", [Db("x")], default));
    }

    [Fact, Trait("Req", "RF076")]
    public async Task Reported_backups_build_a_healthy_chain_and_are_audited()
    {
        var (_, agentId, thumb, dbId) = await WithDatabaseAsync();

        await _sut.ReportBackupAsync(agentId, thumb, Backup("Full", 100, 200, 0), default);
        await _sut.ReportBackupAsync(agentId, thumb, Backup("TransactionLog", 150, 300, 1), default);

        var db = await _sut.GetDatabaseAsync(dbId, default);
        Assert.Equal("Healthy", db!.BackupChain.State);
        Assert.Equal(1, db.BackupChain.LogsSinceFull);
        Assert.Equal(Now.AddMinutes(1).AddSeconds(2), db.BackupChain.RecoveryPoint);
        var backups = await _sut.ListBackupsAsync(dbId, 50, default);
        Assert.Equal(2, backups.Count);
        Assert.Equal("300", backups[0].LastLsn);
        Assert.Equal("Verified", backups[0].Status);
        Assert.Contains(_audit.Entries, e => e.Action == "database.backup.full" && e.Result == "Success" && e.Actor == $"agent/{agentId}");
        Assert.Contains(_audit.Entries, e => e.Action == "database.backup.log" && e.Result == "Success");
        Assert.Contains("backup:Verified", _notifier.Events);
    }

    [Fact, Trait("Req", "RF076")]
    public async Task Gap_in_logs_shows_broken_chain()
    {
        var (_, agentId, thumb, dbId) = await WithDatabaseAsync();
        await _sut.ReportBackupAsync(agentId, thumb, Backup("Full", 100, 200, 0), default);
        await _sut.ReportBackupAsync(agentId, thumb, Backup("TransactionLog", 150, 300, 1), default);
        await _sut.ReportBackupAsync(agentId, thumb, Backup("TransactionLog", 350, 400, 2), default);

        var db = await _sut.GetDatabaseAsync(dbId, default);
        Assert.Equal("Broken", db!.BackupChain.State);
        Assert.Equal("300", db.BackupChain.BrokenAfterLsn);
    }

    [Fact, Trait("Req", "RF078")]
    public async Task Failed_and_transfer_failed_backups_are_recorded_and_audited_as_failures()
    {
        var (_, agentId, thumb, dbId) = await WithDatabaseAsync();

        await _sut.ReportBackupAsync(agentId, thumb, Backup("Full", 0, 0, 0, ok: false), default);
        await _sut.ReportBackupAsync(agentId, thumb, Backup("Full", 100, 200, 1) with { TransferError = "SHA-256 divergente" }, default);

        var backups = await _sut.ListBackupsAsync(dbId, 50, default);
        Assert.Contains(backups, b => b.Status == "Failed" && b.Error == "disco cheio");
        Assert.Contains(backups, b => b.Status == "TransferFailed");
        Assert.Equal(2, _audit.Entries.Count(e => e.Action == "database.backup.full" && e.Result == "Failed"));
    }

    [Fact]
    public async Task Same_backup_set_reported_twice_is_stored_once()
    {
        var (_, agentId, thumb, _) = await WithDatabaseAsync();
        var b = Backup("Full", 100, 200, 0);
        await _sut.ReportBackupAsync(agentId, thumb, b, default);
        await _sut.ReportBackupAsync(agentId, thumb, b, default);
        Assert.Single(_dbs.Backups);
    }

    [Fact]
    public async Task Backup_of_unknown_database_is_rejected()
    {
        var (_, agentId, thumb, _) = await WithDatabaseAsync();
        await Assert.ThrowsAsync<DomainException>(() =>
            _sut.ReportBackupAsync(agentId, thumb, Backup("Full", 1, 2, 0) with { DatabaseName = "Fantasma" }, default));
    }

    [Fact, Trait("Req", "RF068")]
    public async Task Manual_backup_creates_command_and_is_audited()
    {
        var (_, agentId, thumb, dbId) = await WithDatabaseAsync();

        var op = await _sut.RequestBackupAsync(dbId, "Full", "k1", Dba, default);

        Assert.Equal("BackupFull", op.OperationType);
        var cmd = Assert.Single(_commands.Commands);
        Assert.Equal(AgentCommandType.BackupFull, cmd.CommandType);
        Assert.Contains("FiadoDigital", cmd.Payload);
        Assert.Equal(agentId, cmd.AgentId);
        Assert.Equal("database/FiadoDigital", cmd.Target);
        Assert.Contains(_audit.Entries, e => e.Action == "database.backup.full" && e.Result == "Requested" && e.Actor == "dba@bonomi");

        Assert.Equal(op.OperationId, (await _sut.RequestBackupAsync(dbId, "Full", "k1", Dba, default)).OperationId);
        var pulled = await _docker.PullCommandsAsync(agentId, thumb, 10, default);
        Assert.Equal("BackupFull", Assert.Single(pulled).Type);
    }

    [Fact]
    public async Task Log_backup_of_simple_database_is_a_conflict()
    {
        var (_, _, _, dbId) = await WithDatabaseAsync("SIMPLE");
        await Assert.ThrowsAsync<ConflictException>(() => _sut.RequestBackupAsync(dbId, "Log", null, Dba, default));
    }

    [Theory]
    [InlineData("Differential")]
    [InlineData("")]
    public async Task Unsupported_backup_type_is_rejected(string type)
    {
        var (_, _, _, dbId) = await WithDatabaseAsync();
        await Assert.ThrowsAsync<DomainException>(() => _sut.RequestBackupAsync(dbId, type, null, Dba, default));
    }

    [Fact, Trait("Req", "RF062")]
    public async Task Express_near_limit_is_flagged()
    {
        var (serverId, agentId, thumb) = await AgentAsync();
        await _sut.ReportDatabasesAsync(agentId, thumb, [Db("Grande", data: 10_400_000_000)], default);
        Assert.Equal("Critical", (await _sut.ListDatabasesAsync(serverId, default)).Single().ExpressLimitStatus);
    }

    [Fact, Trait("Req", "CT019")]
    public async Task Restore_test_is_queued_idempotent_audited_and_reported()
    {
        var (_, agentId, thumb, dbId) = await WithDatabaseAsync();

        var op = await _sut.RequestRestoreTestAsync(dbId, "rt-1", Dba, default);

        Assert.Equal("RestoreTest", op.OperationType);
        var cmd = Assert.Single(_commands.Commands);
        Assert.Equal(AgentCommandType.RestoreTest, cmd.CommandType);
        Assert.Contains("FiadoDigital", cmd.Payload);
        Assert.Contains(_audit.Entries, e => e.Action == "database.restore-test" && e.Result == "Requested");
        Assert.Equal(op.OperationId, (await _sut.RequestRestoreTestAsync(dbId, "rt-1", Dba, default)).OperationId);

        var pulled = Assert.Single(await _docker.PullCommandsAsync(agentId, thumb, 10, default));
        await _docker.ReportCommandResultAsync(agentId, thumb, AgentCommandResult.Success(pulled.Id,
            """{"fullFile":"F.bak","logsApplied":4,"recoveryPoint":"2026-12-09T11:59:30+00:00","checkDb":"OK","rows":120,"durationMs":2100}"""), default);

        var t = Assert.Single(await _sut.ListRestoreTestsAsync(dbId, 10, default));
        Assert.Equal("Succeeded", t.Status);
        Assert.Equal(4, t.LogsApplied);
        Assert.Equal("OK", t.CheckDb);
        Assert.Equal(120, t.Rows);
        Assert.Equal(DateTimeOffset.Parse("2026-12-09T11:59:30Z"), t.RecoveryPoint);
        Assert.Equal("dba@bonomi", t.RequestedBy);
    }

    [Fact, Trait("Req", "CT019")]
    public async Task Restore_test_failure_keeps_the_error()
    {
        var (_, agentId, thumb, dbId) = await WithDatabaseAsync();
        await _sut.RequestRestoreTestAsync(dbId, null, Dba, default);
        var pulled = Assert.Single(await _docker.PullCommandsAsync(agentId, thumb, 10, default));
        await _docker.ReportCommandResultAsync(agentId, thumb, AgentCommandResult.Failure(pulled.Id, "Nenhum backup completo disponível."), default);

        var t = Assert.Single(await _sut.ListRestoreTestsAsync(dbId, 10, default));
        Assert.Equal("Failed", t.Status);
        Assert.Equal("Nenhum backup completo disponível.", t.Error);
        Assert.Null(t.LogsApplied);
    }
}
