using Bonomi.BIM.Agent.SqlServer;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

internal sealed class FakeMonitor : IDatabaseMonitor
{
    public List<DatabaseReport> Databases { get; } = new();
    public int Calls { get; private set; }
    public Task<IReadOnlyList<DatabaseReport>> CollectAsync(CancellationToken ct) { Calls++; return Task.FromResult<IReadOnlyList<DatabaseReport>>(Databases.ToList()); }

    public void Add(string name, string recovery = "FULL", string state = "ONLINE")
        => Databases.Add(new("MSSQLSERVER", "16.0", "Express Edition", 4, name, state, recovery, 100, 50, 10, 1));
}

internal sealed class FakeExecutor(Func<DateTimeOffset> clock) : IBackupExecutor
{
    public List<(string Db, SqlBackupKind Kind, Guid? Command)> Runs { get; } = new();
    public bool Fail { get; set; }
    public LastBackups Initial { get; set; } = new(null, null);

    public Task<BackupReport> BackupAsync(string database, SqlBackupKind kind, CancellationToken ct, Guid? commandId = null)
    {
        Runs.Add((database, kind, commandId));
        var type = kind == SqlBackupKind.Full ? "Full" : "TransactionLog";
        var now = clock();
        return Task.FromResult(Fail
            ? BackupReport.Failure("MSSQLSERVER", database, type, "disco cheio", now, commandId)
            : new BackupReport("MSSQLSERVER", database, type, true, null, $"{database}_{Runs.Count}.bak", $"/b/{database}_{Runs.Count}.bak", 10,
                new string('a', 64), 1, 2, 1, 0, Guid.Empty, Guid.Empty, Guid.NewGuid(), now, now, commandId));
    }

    public Task<LastBackups> GetLastBackupsAsync(string database, CancellationToken ct) => Task.FromResult(Initial);
    public List<(string Db, BackupPolicy Policy)> Retentions { get; } = new();
    public Task<IReadOnlyList<string>> ApplyRetentionAsync(string database, BackupPolicy policy, DateTimeOffset now, CancellationToken ct)
    {
        Retentions.Add((database, policy));
        return Task.FromResult<IReadOnlyList<string>>([]);
    }
    public string LocalPathOf(BackupReport report) => Path.Combine("/nao/existe", report.FileName!);
}

internal sealed class FakeSqlGateway : ISqlGateway
{
    public List<IReadOnlyList<DatabaseReport>> Inventories { get; } = new();
    public List<BackupReport> Backups { get; } = new();
    public bool Down { get; set; }
    public IReadOnlyList<Bonomi.BIM.Contracts.Databases.AgentBackupPolicy>? Policies { get; set; }
    public int PolicyCalls { get; private set; }

    public Task<IReadOnlyList<Bonomi.BIM.Contracts.Databases.AgentBackupPolicy>?> GetBackupPoliciesAsync(CancellationToken ct)
    {
        PolicyCalls++;
        if (Down) throw new HttpRequestException("BIM fora do ar");
        return Task.FromResult(Policies);
    }

    public Task ReportDatabasesAsync(IReadOnlyList<DatabaseReport> databases, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("BIM fora do ar");
        Inventories.Add(databases);
        return Task.CompletedTask;
    }

    public Task ReportBackupAsync(BackupReport backup, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("BIM fora do ar");
        Backups.Add(backup);
        return Task.CompletedTask;
    }
}

[Trait("Req", "RF067")]
public class SqlServerAgentLoopTests
{
    private DateTimeOffset _now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private readonly FakeMonitor _monitor = new();
    private readonly FakeSqlGateway _gateway = new();
    private readonly FakeExecutor _executor;

    public SqlServerAgentLoopTests() => _executor = new FakeExecutor(() => _now);

    private SqlServerAgentLoop Loop(bool automatic = true, string[]? only = null, BackupTransfer? transfer = null)
        => new(_monitor, new SqlBackupCoordinator(_executor, transfer, () => _now), new BackupPolicy(new TimeOnly(2, 0), 30),
            automatic, only ?? ["*"], () => _now, TimeSpan.FromSeconds(60));

    [Fact, Trait("CT", "CT011"), Trait("Req", "RF098")]
    public async Task Backups_continue_while_bim_is_down_and_reports_are_sent_later_in_order()
    {
        _monitor.Add("FiadoDigital");
        var loop = Loop();
        _gateway.Down = true;

        await loop.RunOnceAsync(_gateway, default);
        _now = _now.AddSeconds(31);
        await loop.RunOnceAsync(_gateway, default);

        Assert.Equal([SqlBackupKind.Full, SqlBackupKind.Log], _executor.Runs.Select(r => r.Kind));
        Assert.Empty(_gateway.Backups);

        _gateway.Down = false;
        await loop.RunOnceAsync(_gateway, default);

        Assert.Equal(["Full", "TransactionLog"], _gateway.Backups.Take(2).Select(b => b.BackupType));
        Assert.Single(_gateway.Inventories);
    }

    [Fact, Trait("Req", "RF051")]
    public async Task Reports_inventory_on_first_cycle_and_then_every_interval()
    {
        _monitor.Add("Fiado");
        var loop = Loop(automatic: false);

        await loop.RunOnceAsync(_gateway, default);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Single(_gateway.Inventories);

        _now = _now.AddSeconds(61);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(2, _gateway.Inventories.Count);
    }

    [Fact]
    public async Task First_backup_is_full_then_logs_follow_the_interval()
    {
        _monitor.Add("Fiado");
        var loop = Loop();

        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(("Fiado", SqlBackupKind.Full, (Guid?)null), Assert.Single(_executor.Runs));

        _now = _now.AddSeconds(5);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(SqlBackupKind.Log, _executor.Runs[1].Kind);

        _now = _now.AddSeconds(10);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(2, _executor.Runs.Count);

        _now = _now.AddSeconds(25);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(3, _executor.Runs.Count);
        Assert.Equal(3, _gateway.Backups.Count);
    }

    [Fact]
    public async Task Simple_recovery_and_offline_databases_get_no_log_backups()
    {
        _monitor.Add("Simples", recovery: "SIMPLE");
        _monitor.Add("Offline", state: "OFFLINE");
        var loop = Loop();
        _executor.Initial = new LastBackups(_now.AddHours(-1), null);

        await loop.RunOnceAsync(_gateway, default);

        Assert.Empty(_executor.Runs);
    }

    [Fact]
    public async Task Allowlist_limits_scheduled_backups()
    {
        _monitor.Add("Fiado");
        _monitor.Add("Outro");
        await Loop(only: ["Fiado"]).RunOnceAsync(_gateway, default);
        Assert.All(_executor.Runs, r => Assert.Equal("Fiado", r.Db));
    }

    [Fact, Trait("Req", "D55")]
    public async Task Without_allowlist_no_database_gets_automatic_backups()
    {
        _monitor.Add("FiadoDigital");
        _monitor.Add("Transparencia");
        var loop = Loop(only: []);

        await loop.RunOnceAsync(_gateway, default);

        Assert.Empty(_executor.Runs);
        Assert.Single(_gateway.Inventories); // o monitoramento continua
    }

    [Fact, Trait("Req", "D55")]
    public async Task Allowlist_ignores_case_and_star_means_all()
    {
        _monitor.Add("FiadoDigital");
        _monitor.Add("Outro");

        await Loop(only: ["fiadodigital"]).RunOnceAsync(_gateway, default);
        Assert.Equal(["FiadoDigital"], _executor.Runs.Select(r => r.Db).Distinct());

        _executor.Runs.Clear();
        await Loop(only: ["*"]).RunOnceAsync(_gateway, default);
        Assert.Equal(["FiadoDigital", "Outro"], _executor.Runs.Select(r => r.Db).Distinct().Order());
    }

    [Fact, Trait("Req", "RF078")]
    public async Task Failure_is_reported_and_retried_only_after_backoff()
    {
        _monitor.Add("Fiado");
        _executor.Fail = true;
        var loop = Loop();

        await loop.RunOnceAsync(_gateway, default);
        Assert.False(Assert.Single(_gateway.Backups).Succeeded);

        _now = _now.AddSeconds(10);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Single(_executor.Runs);

        _now = _now.AddSeconds(60);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(2, _executor.Runs.Count);
    }

    [Fact, Trait("Req", "RF068")]
    public async Task Manual_backup_goes_through_the_coordinator_with_command_id()
    {
        var coordinator = new SqlBackupCoordinator(_executor, null, () => _now);
        var command = Guid.NewGuid();

        var report = await coordinator.RunAsync(_gateway, "Fiado", SqlBackupKind.Full, command, default);

        Assert.True(report.Succeeded);
        Assert.Equal(command, _gateway.Backups.Single().CommandId);
    }

    [Fact, Trait("Req", "RF070")]
    public async Task Transfer_failure_is_attached_to_the_report()
    {
        _monitor.Add("Fiado");
        var target = Path.Combine(Path.GetTempPath(), $"bim-t-{Guid.NewGuid():N}");
        try
        {
            await Loop(transfer: new BackupTransfer(target)).RunOnceAsync(_gateway, default);
            var report = Assert.Single(_gateway.Backups);
            Assert.True(report.Succeeded);
            Assert.NotNull(report.TransferError);
        }
        finally { if (Directory.Exists(target)) Directory.Delete(target, true); }
    }
}
