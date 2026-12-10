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
    public Task SetReadWriteAsync(string database, CancellationToken ct)
    {
        Calls.Add($"readwrite:{database}");
        Databases[database] = Databases[database] with { ReadOnly = false };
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

    [Fact, Trait("Req", "RF099")]
    public async Task Primary_with_sql_down_still_reports_it_even_though_shipping_fails()
    {
        // Achado no laboratório: com o SQL parado, listar os backups lançava exceção e o voto do BIM nunca chegava.
        _gateway.Assignments = [Assignment("Primary")];
        _sql.Reachable = false;
        _source.Failure = new InvalidOperationException("A network-related error occurred");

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
        // Arquivos antigos na pasta de entrada são de outra linhagem: a réplica tem de nascer do backup completo novo.
        Assert.Equal(["LabDb", "LabDb"], _restorer.Cleared);
    }

    [Fact, Trait("Req", "RF085")]
    public async Task Planned_fence_in_direct_mode_ships_the_tail_log_to_the_target_agent()
    {
        _sql.Databases["LabDb"] = new DatabaseStatus("ONLINE", false, "MULTI_USER");
        var file = Path.Combine(_state, "t.trn");
        await File.WriteAllBytesAsync(file, [1, 2, 3]);
        _source.Backups["LabDb"] = [new ShippableBackup(new BackupManifest(1, "LabDb", "TransactionLog", "t.trn", 3,
            "039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81", Guid.NewGuid(), 100, 1200, 100, Guid.NewGuid(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), file)];
        var peers = new FakePeerShipper();
        var target = new ShippingTarget(Guid.NewGuid(), null, "agent02:8444", Guid.NewGuid(), "TH");
        var actions = new FailoverActions(_sql, _source, new BackupShipper(), _restorer, (_, _) => Task.FromResult((true, (string?)null)), "/b", peers);

        var lsns = await actions.FenceAsync(new FenceCommandPayload(["LabDb"], "", target, Group, 3), default);

        var call = Assert.Single(peers.Calls);
        Assert.Equal(target, call.Target);
        Assert.Equal(3, call.Generation);
        Assert.Equal("1200", lsns["LabDb"]);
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

/// <summary>Executor que acusa duas execuções ao mesmo tempo.</summary>
internal sealed class ConcurrencyProbeExecutor : IRestoreExecutor
{
    private int _running;
    public int MaxConcurrent { get; private set; }

    public async Task<string?> GetDatabaseStateAsync(string database, CancellationToken ct)
    {
        MaxConcurrent = Math.Max(MaxConcurrent, Interlocked.Increment(ref _running));
        await Task.Delay(50, ct);
        Interlocked.Decrement(ref _running);
        return null;
    }
    public Task<RestoredPosition?> GetRestoredPositionAsync(string database, CancellationToken ct) => Task.FromResult<RestoredPosition?>(null);
    public Task<BackupHeader> ReadHeaderAsync(string serverPath, CancellationToken ct) => throw new NotSupportedException();
    public Task RestoreFullAsync(string database, string serverPath, CancellationToken ct, bool replace = false) => Task.CompletedTask;
    public Task RestoreLogAsync(string database, string serverPath, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<RestoreHistoryEntry>> ListRecentRestoresAsync(string database, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RestoreHistoryEntry>>([]);
}

public sealed class RestoreWorkerConcurrencyTests
{
    [Fact, Trait("Req", "RF110")]
    public async Task Clearing_the_inbox_removes_old_backups_but_keeps_the_rejected_evidence()
    {
        var dir = Files.TempDir();
        var db = Directory.CreateDirectory(Path.Combine(dir, "LabDb"));
        await File.WriteAllTextAsync(Path.Combine(db.FullName, "LabDb_FULL_1.bak"), "x");
        await File.WriteAllTextAsync(Path.Combine(db.FullName, "LabDb_FULL_1.bak.json"), "{}");
        var rejected = Directory.CreateDirectory(Path.Combine(db.FullName, RestoreWorker.RejectedFolder));
        await File.WriteAllTextAsync(Path.Combine(rejected.FullName, "LabDb_LOG_2.trn"), "x");

        await new RestoreWorker(new ConcurrencyProbeExecutor(), dir, "/srv/inbox").ClearInboxAsync("LabDb", default);

        Assert.Empty(Directory.GetFiles(db.FullName));
        Assert.Single(Directory.GetFiles(rejected.FullName));
    }

    [Fact, Trait("CT", "CT024")]
    public async Task Loop_and_failover_command_never_restore_at_the_same_time()
    {
        // O laço de sincronização e o comando RestoreLog usam o mesmo RestoreWorker; durante um RESTORE em andamento
        // o redo_start_lsn some e a outra execução leria "sem posição" (achado no laboratório).
        var dir = Files.TempDir();
        var probe = new ConcurrencyProbeExecutor();
        var worker = new RestoreWorker(probe, dir, "/srv/inbox");

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => worker.RunAsync("LabDb", "LabDb", false, default)));

        Assert.Equal(1, probe.MaxConcurrent);
    }
}
