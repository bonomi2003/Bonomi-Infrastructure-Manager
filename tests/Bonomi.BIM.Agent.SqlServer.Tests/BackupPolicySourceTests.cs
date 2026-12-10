using Bonomi.BIM.Agent.SqlServer;
using Bonomi.BIM.Contracts.Databases;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>Política vinda do BIM por banco, com cache em disco (SDD §19.2).</summary>
[Trait("Req", "RF063")]
public class BackupPolicySourceTests : IDisposable
{
    private DateTimeOffset _now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private readonly FakeMonitor _monitor = new();
    private readonly FakeSqlGateway _gateway = new();
    private readonly FakeExecutor _executor;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bim-policy-{Guid.NewGuid():N}");
    private static readonly BackupPolicy Fallback = new(new TimeOnly(2, 0), 30);

    public BackupPolicySourceTests() => _executor = new FakeExecutor(() => _now) { Initial = new LastBackups(new(2026, 12, 9, 11, 0, 0, TimeSpan.Zero), null) };
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private static AgentBackupPolicy Policy(string db, int log = 60, bool retention = false)
        => new("MSSQLSERVER", db, "02:00", true, log, 0, 0, "03:00", 30, 7, 7, 12, retention);

    private BackupPolicySource Source() => new(Fallback, Path.Combine(_dir, "backup-policies.json"), () => _now, TimeSpan.FromMinutes(1));

    private SqlServerAgentLoop Loop(BackupPolicySource source, string[]? only = null)
        => new(_monitor, new SqlBackupCoordinator(_executor, null, () => _now), Fallback, true, only ?? ["*"], () => _now, TimeSpan.FromSeconds(60),
            policies: source);

    [Fact, Trait("Req", "D55")]
    public async Task Panel_switch_turns_on_automatic_backup_without_touching_the_server()
    {
        _monitor.Add("FiadoDigital");
        _monitor.Add("Transparencia");
        _gateway.Policies = [Policy("FiadoDigital") with { AutomaticEnabled = true }, Policy("Transparencia")];

        await Loop(Source(), only: []).RunOnceAsync(_gateway, default);

        Assert.NotEmpty(_executor.Runs);
        Assert.All(_executor.Runs, r => Assert.Equal("FiadoDigital", r.Db));
    }

    [Fact, Trait("Req", "D55")]
    public async Task Policy_switch_survives_agent_restart_while_bim_is_down()
    {
        _gateway.Policies = [Policy("FiadoDigital") with { AutomaticEnabled = true }];
        await Source().RefreshAsync(_gateway, default);
        _gateway.Down = true;
        var restarted = Source();
        await restarted.RefreshAsync(_gateway, default);
        Assert.True(restarted.For("FiadoDigital").AutomaticEnabled);
        Assert.False(restarted.For("Outro").AutomaticEnabled);
    }

    [Fact]
    public async Task Each_database_follows_its_own_policy_from_bim()
    {
        _monitor.Add("FiadoDigital");
        _monitor.Add("Outro");
        _gateway.Policies = [Policy("FiadoDigital", log: 60)];
        var loop = Loop(Source());

        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(2, _executor.Runs.Count(r => r.Kind == SqlBackupKind.Log)); // primeiro log de cada um

        _now = _now.AddSeconds(31);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(["Outro"], _executor.Runs.Skip(2).Select(r => r.Db)); // FiadoDigital só a cada 60 s

        _now = _now.AddSeconds(30);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Contains(_executor.Runs.Skip(3), r => r.Db == "FiadoDigital");
    }

    [Fact]
    public async Task Last_policy_is_kept_on_disk_and_used_while_bim_is_down()
    {
        _gateway.Policies = [Policy("FiadoDigital", log: 600)];
        await Source().RefreshAsync(_gateway, default);

        _gateway.Down = true;
        var restarted = Source();
        await restarted.RefreshAsync(_gateway, default);

        Assert.Equal(600, restarted.For("FiadoDigital").LogIntervalSeconds);
        Assert.Equal(30, restarted.For("SemPolitica").LogIntervalSeconds);
    }

    [Fact]
    public async Task Policies_are_refreshed_only_after_the_interval()
    {
        var source = Source();
        _gateway.Policies = [Policy("FiadoDigital")];
        await source.RefreshAsync(_gateway, default);
        await source.RefreshAsync(_gateway, default);
        Assert.Equal(1, _gateway.PolicyCalls);

        _now = _now.AddMinutes(1);
        await source.RefreshAsync(_gateway, default);
        Assert.Equal(2, _gateway.PolicyCalls);
    }

    [Fact, Trait("Req", "RF072")]
    public async Task Retention_runs_hourly_and_only_when_enabled()
    {
        _monitor.Add("FiadoDigital");
        _monitor.Add("SemLimpeza");
        _gateway.Policies = [Policy("FiadoDigital", retention: true)];
        var loop = Loop(Source());

        await loop.RunOnceAsync(_gateway, default);
        _now = _now.AddMinutes(30);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(["FiadoDigital"], _executor.Retentions.Select(r => r.Db));
        Assert.True(_executor.Retentions[0].Policy.RetentionEnabled);

        _now = _now.AddMinutes(31);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(2, _executor.Retentions.Count);
    }

    [Fact]
    public void Converts_the_bim_policy_with_every_field()
    {
        var p = BackupPolicySource.ToPolicy(new AgentBackupPolicy("MSSQLSERVER", "X", "01:30", false, 45, 4, 2, "05:15", 40, 8, 9, 6, true));
        Assert.Equal(new BackupPolicy(new TimeOnly(1, 30), 45, 4, 2, new TimeOnly(5, 15), false)
            { FullRetentionDays = 40, DifferentialRetentionDays = 8, LogRetentionDays = 9, MonthlyRetentionMonths = 6, RetentionEnabled = true }, p);
    }
}
