using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Failover;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

internal sealed class FakeProbe : IPrimaryProbe
{
    public bool Reachable { get; set; } = true;
    public List<string> Endpoints { get; } = new();
    public Task<bool> CanConnectAsync(string endpoint, CancellationToken ct) { Endpoints.Add(endpoint); return Task.FromResult(Reachable); }
}

internal sealed class FakeFailoverSql : IFailoverSql
{
    public Dictionary<string, DatabaseStatus> Databases { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Reachable { get; set; } = true;
    public List<string> Calls { get; } = new();

    public Task<bool> IsReachableAsync(CancellationToken ct) => Task.FromResult(Reachable);
    public Task<DatabaseStatus?> GetStatusAsync(string database, CancellationToken ct) => Task.FromResult(Databases.GetValueOrDefault(database));
    public Task SetReadOnlyAsync(string database, CancellationToken ct)
    {
        Calls.Add($"readonly:{database}");
        Databases[database] = Databases[database] with { ReadOnly = true };
        return Task.CompletedTask;
    }
    public Task RecoverAsync(string database, CancellationToken ct)
    {
        Calls.Add($"recover:{database}");
        Databases[database] = new DatabaseStatus("ONLINE", false, "MULTI_USER");
        return Task.CompletedTask;
    }
    public Task<string?> PreserveAndDropAsync(string database, string serverDirectory, CancellationToken ct)
    {
        Calls.Add($"drop:{database}");
        var existed = Databases.Remove(database);
        return Task.FromResult(existed ? $"{serverDirectory}/preserved/{database}.bak" : null);
    }
}

[Trait("Module", "MOD-08")]
public sealed class FailoverAgentLoopTests : IDisposable
{
    private readonly string _state = Files.TempDir();
    private readonly FakeSyncGateway _gateway = new();
    private readonly FakeShippingSource _source = new();
    private readonly FakeRestorer _restorer = new();
    private readonly FakeProbe _probe = new();
    private readonly FakeFailoverSql _sql = new();
    private readonly FencedDatabases _fenced = new();
    private static readonly Guid Group = Guid.NewGuid();

    public void Dispose()
    {
        try { Directory.Delete(_state, true); } catch (IOException) { }
    }

    private SyncAgentLoop Loop() => new(_source, new BackupShipper(), _restorer, _state, null, _probe, _sql, _fenced);

    private static SyncAssignment Assignment(string role, long generation = 1, string? endpoint = "sql01:1433")
        => new(Group, "G", role, role == "Witness" ? [] : ["LabDb"], [], false, 10, generation, endpoint);

    [Fact, Trait("Req", "RF100")]
    public async Task Witness_votes_unavailable_only_after_three_failed_probes()
    {
        _gateway.Assignments = [Assignment("Witness")];
        var loop = Loop();
        _probe.Reachable = false;

        for (var i = 0; i < 3; i++) await loop.RunOnceAsync(_gateway, default);
        _probe.Reachable = true;
        await loop.RunOnceAsync(_gateway, default);

        Assert.Equal([false, false, true, false], _gateway.Reports.Select(r => r.Probe!.PrimaryUnavailable));
        Assert.Equal([1, 2, 3, 0], _gateway.Reports.Select(r => r.Probe!.ConsecutiveFailures));
        Assert.All(_probe.Endpoints, e => Assert.Equal("sql01:1433", e));
        Assert.Empty(_restorer.Runs);
    }

    [Fact, Trait("Req", "RF099")]
    public async Task Secondary_report_carries_the_probe_and_primary_reports_sql_reachability()
    {
        _gateway.Assignments = [Assignment("Secondary")];
        await Loop().RunOnceAsync(_gateway, default);
        Assert.NotNull(Assert.Single(_gateway.Reports).Probe);

        _gateway.Reports.Clear();
        _gateway.Assignments = [Assignment("Primary")];
        _sql.Reachable = false;
        await Loop().RunOnceAsync(_gateway, default);
        Assert.False(Assert.Single(_gateway.Reports).SqlReachable);
    }

    [Fact, Trait("CT", "CT013")]
    public async Task Fenced_server_puts_its_databases_in_read_only_and_marks_them()
    {
        _sql.Databases["LabDb"] = new DatabaseStatus("ONLINE", false, "MULTI_USER");
        _gateway.Assignments = [Assignment("Fenced", generation: 2, endpoint: null)];
        var loop = Loop();

        await loop.RunOnceAsync(_gateway, default);
        await loop.RunOnceAsync(_gateway, default);

        Assert.Equal(["readonly:LabDb"], _sql.Calls);
        Assert.True(_fenced.Contains("LabDb"));
        Assert.Empty(_gateway.Reports);

        _gateway.Assignments = [Assignment("Secondary", generation: 2)]; // reconstruído
        await loop.RunOnceAsync(_gateway, default);
        Assert.False(_fenced.Contains("LabDb"));
    }

    [Fact, Trait("Req", "RF105")]
    public async Task An_older_generation_never_overrides_the_cached_one()
    {
        _sql.Databases["LabDb"] = new DatabaseStatus("ONLINE", false, "MULTI_USER");
        _gateway.Assignments = [Assignment("Fenced", generation: 2, endpoint: null)];
        await Loop().RunOnceAsync(_gateway, default);

        _gateway.Assignments = [Assignment("Primary", generation: 1)]; // resposta antiga
        await Loop().RunOnceAsync(_gateway, default);

        Assert.True(_fenced.Contains("LabDb"));
        Assert.DoesNotContain(_gateway.Reports, r => r.SqlReachable is not null);
    }

    // ---- Ações dos comandos ----

    private FailoverActions Actions(Func<string, CancellationToken, Task<(bool, string?)>>? tail = null)
        => new(_sql, _source, new BackupShipper(), _restorer, tail ?? ((_, _) => Task.FromResult((true, (string?)null))), "/var/opt/mssql/backup");

    [Fact, Trait("CT", "CT024")]
    public async Task Promote_is_idempotent()
    {
        _sql.Databases["LabDb"] = new DatabaseStatus("RESTORING", false, "MULTI_USER");
        var a = Actions();
        await a.PromoteAsync(new DatabasesPayload(["LabDb"]), default);
        await a.PromoteAsync(new DatabasesPayload(["LabDb"]), default);
        Assert.Equal(["recover:LabDb"], _sql.Calls);
        Assert.Contains("ONLINE READ_WRITE", await a.ValidateAsync(new DatabasesPayload(["LabDb"]), default));
    }

    [Fact]
    public async Task Validate_refuses_read_only_or_restoring()
    {
        _sql.Databases["LabDb"] = new DatabaseStatus("ONLINE", true, "MULTI_USER");
        await Assert.ThrowsAsync<FailoverActionException>(() => Actions().ValidateAsync(new DatabasesPayload(["LabDb"]), default));
    }

    [Fact, Trait("Req", "RF111")]
    public async Task Apply_fails_when_the_replica_has_not_reached_the_tail_log()
    {
        _sql.Databases["LabDb"] = new DatabaseStatus("RESTORING", false, "MULTI_USER");
        var ex = await Assert.ThrowsAsync<FailoverActionException>(() => Actions().ApplyAsync(
            new ApplyLogsPayload(["LabDb"], new Dictionary<string, string> { ["LabDb"] = "999" }), default));
        Assert.Contains("999", ex.Message);

        var ok = await Actions().ApplyAsync(new ApplyLogsPayload(["LabDb"], new Dictionary<string, string> { ["LabDb"] = "10" }), default);
        Assert.Equal("10", ok["LabDb"].Lsn);
    }

    [Fact, Trait("CT", "CT024")]
    public async Task Apply_after_promotion_is_a_no_op()
    {
        _sql.Databases["LabDb"] = new DatabaseStatus("ONLINE", false, "MULTI_USER");
        var r = await Actions().ApplyAsync(new ApplyLogsPayload(["LabDb"], null), default);
        Assert.Null(r["LabDb"].Lsn);
        Assert.Empty(_restorer.Runs);
    }

    [Fact, Trait("Req", "RF110")]
    public async Task Rebuild_preserves_then_drops_and_is_idempotent()
    {
        _sql.Databases["LabDb"] = new DatabaseStatus("ONLINE", true, "MULTI_USER");
        var first = await Actions().PreserveAndDropAsync(new DatabasesPayload(["LabDb"]), default);
        var second = await Actions().PreserveAndDropAsync(new DatabasesPayload(["LabDb"]), default);
        Assert.Contains("preserved", first);
        Assert.Contains("já removido", second);
    }

    [Fact]
    public async Task Fence_fails_when_the_tail_log_fails()
    {
        _sql.Databases["LabDb"] = new DatabaseStatus("ONLINE", false, "MULTI_USER");
        var ex = await Assert.ThrowsAsync<FailoverActionException>(() => Actions((_, _) => Task.FromResult((false, (string?)"disco cheio")))
            .FenceAsync(new FenceCommandPayload(["LabDb"], _state), default));
        Assert.Contains("disco cheio", ex.Message);
    }
}
