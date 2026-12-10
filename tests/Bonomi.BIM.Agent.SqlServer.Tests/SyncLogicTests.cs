using System.Security.Cryptography;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

internal static class Files
{
    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), $"bim-sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(d);
        return d;
    }

    public static async Task<ShippableBackup> BackupAsync(string dir, string db, string name, decimal first, decimal last, string type = "TransactionLog")
    {
        var path = Path.Combine(dir, name);
        var bytes = RandomNumberGenerator.GetBytes(4096);
        await File.WriteAllBytesAsync(path, bytes);
        var at = new DateTimeOffset(2026, 12, 9, 14, 0, 0, TimeSpan.Zero).AddSeconds((double)last);
        return new ShippableBackup(new BackupManifest(1, db, type, name, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Guid.NewGuid(), first, last, 0, Guid.Empty, at.AddSeconds(-1), at), path);
    }
}

[Trait("Req", "RF085")]
public sealed class BackupShipperTests : IDisposable
{
    private readonly string _src = Files.TempDir();
    private readonly string _dst = Files.TempDir();

    [Fact, Trait("Req", "RF086")]
    public async Task Relative_destination_is_an_error_not_a_local_folder()
    {
        // No Linux, \\SQL-02\bim-inbox virava uma pasta relativa e o envio "dava certo" sem chegar a lugar nenhum.
        var b = await Files.BackupAsync(_src, "FiadoDigital", "F_LOG_1.trn", 10, 20);
        var r = await new BackupShipper().ShipAsync("FiadoDigital", [b], "relativa/inbox", default);
        Assert.Equal(0, r.Shipped);
        Assert.Contains("absoluto", r.Error);
        Assert.False(Directory.Exists("relativa"));
    }

    [Fact, Trait("Req", "RF086")]
    public async Task Ships_data_then_manifest_and_is_idempotent()
    {
        var b = await Files.BackupAsync(_src, "FiadoDigital", "F_LOG_1.trn", 10, 20);

        var first = await new BackupShipper().ShipAsync("FiadoDigital", [b], _dst, default);
        var second = await new BackupShipper().ShipAsync("FiadoDigital", [b], _dst, default);

        Assert.Equal((1, (string?)null), (first.Shipped, first.Error));
        Assert.Equal(0, second.Shipped);
        var target = Path.Combine(_dst, "FiadoDigital", "F_LOG_1.trn");
        Assert.Equal(await File.ReadAllBytesAsync(b.LocalPath), await File.ReadAllBytesAsync(target));
        var manifest = await BackupManifest.TryReadAsync(target + ".json", default);
        Assert.Equal(b.Manifest, manifest);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dst, "FiadoDigital"), "*.partial"));
    }

    [Fact, Trait("CT", "CT006"), Trait("CT", "CT007")]
    public async Task Unreachable_destination_keeps_files_pending_until_it_returns()
    {
        var a = await Files.BackupAsync(_src, "FiadoDigital", "F_LOG_1.trn", 10, 20);
        var b = await Files.BackupAsync(_src, "FiadoDigital", "F_LOG_2.trn", 20, 30);
        var offline = Path.Combine(_dst, "offline");
        await File.WriteAllTextAsync(offline, "não é diretório"); // "rede" indisponível

        var down = await new BackupShipper().ShipAsync("FiadoDigital", [a, b], offline, default);
        Assert.Equal(0, down.Shipped);
        Assert.NotNull(down.Error);

        File.Delete(offline);
        var back = await new BackupShipper().ShipAsync("FiadoDigital", [a, b], offline, default);
        Assert.Equal(2, back.Shipped);
        Assert.Null(back.Error);
    }

    [Fact]
    public async Task Leftover_copy_without_manifest_is_checked_by_hash()
    {
        var good = await Files.BackupAsync(_src, "Db", "good.trn", 1, 2);
        var bad = await Files.BackupAsync(_src, "Db", "bad.trn", 2, 3);
        Directory.CreateDirectory(Path.Combine(_dst, "Db"));
        File.Copy(good.LocalPath, Path.Combine(_dst, "Db", "good.trn"));
        await File.WriteAllTextAsync(Path.Combine(_dst, "Db", "bad.trn"), "lixo de uma cópia interrompida");

        var r = await new BackupShipper().ShipAsync("Db", [good, bad], _dst, default);

        Assert.Equal(2, r.Shipped);
        Assert.Equal(await File.ReadAllBytesAsync(bad.LocalPath), await File.ReadAllBytesAsync(Path.Combine(_dst, "Db", "bad.trn")));
        Assert.True(File.Exists(Path.Combine(_dst, "Db", "good.trn.json")));
    }

    public void Dispose()
    {
        foreach (var d in new[] { _src, _dst }) try { Directory.Delete(d, true); } catch (IOException) { }
    }
}

internal sealed class FakeSyncGateway : ISyncGateway
{
    public List<SyncAssignment> Assignments { get; set; } = new();
    public bool Down { get; set; }
    public List<SyncStatusReport> Reports { get; } = new();

    public Task<IReadOnlyList<SyncAssignment>> GetSyncAssignmentsAsync(CancellationToken ct)
        => Down ? throw new HttpRequestException("BIM fora do ar") : Task.FromResult<IReadOnlyList<SyncAssignment>>(Assignments.ToList());

    public int ReportAttempts { get; private set; }

    public Task ReportSyncStatusAsync(SyncStatusReport report, CancellationToken ct)
    {
        ReportAttempts++;
        if (Down) throw new HttpRequestException("BIM fora do ar");
        Reports.Add(report);
        return Task.CompletedTask;
    }
}

internal sealed class FakeShippingSource : IShippingSource
{
    public Dictionary<string, List<ShippableBackup>> Backups { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Exception? Failure { get; set; }
    public Task<IReadOnlyList<ShippableBackup>> ListShippableAsync(string database, CancellationToken ct)
        => Failure is not null ? Task.FromException<IReadOnlyList<ShippableBackup>>(Failure)
            : Task.FromResult<IReadOnlyList<ShippableBackup>>(Backups.GetValueOrDefault(database) ?? []);
}

internal sealed class FakeRestorer : IReplicaRestorer
{
    public List<(string Db, bool Paused)> Runs { get; } = new();
    public List<string> Cleared { get; } = new();
    public Queue<SyncOperationReport> NextOperations { get; } = new();

    public Task ClearInboxAsync(string sourceDatabase, CancellationToken ct) { Cleared.Add(sourceDatabase); return Task.CompletedTask; }

    public Task<ReplicaRun> RunAsync(string sourceDatabase, string targetDatabase, bool paused, CancellationToken ct)
    {
        Runs.Add((sourceDatabase, paused));
        var ops = NextOperations.ToList();
        NextOperations.Clear();
        return Task.FromResult(new ReplicaRun(new ReplicaStatusReport(sourceDatabase, "RESTORING", 10, DateTimeOffset.UtcNow, 0, null, null), ops));
    }
}

[Trait("Req", "RF098")]
public sealed class SyncAgentLoopTests : IDisposable
{
    private readonly string _state = Files.TempDir();
    private readonly string _src = Files.TempDir();
    private readonly string _dst = Files.TempDir();
    private readonly FakeSyncGateway _gateway = new();
    private readonly FakeShippingSource _source = new();
    private readonly FakeRestorer _restorer = new();
    private static readonly Guid Group = Guid.NewGuid();

    private SyncAgentLoop Loop() => new(_source, new BackupShipper(), _restorer, _state);

    private static SyncAssignment Secondary(bool paused = false) => new(Group, "G", "Secondary", ["FiadoDigital"], [], paused, 30);

    [Fact, Trait("CT", "CT011")]
    public async Task Secondary_keeps_restoring_with_cached_assignments_when_bim_is_down()
    {
        _gateway.Assignments = [Secondary()];
        await Loop().RunOnceAsync(_gateway, default);

        _gateway.Down = true;
        await Loop().RunOnceAsync(_gateway, default); // nova instância: lê do disco

        Assert.Equal(2, _restorer.Runs.Count);
        Assert.Single(_gateway.Reports);
    }

    [Fact, Trait("Req", "RF092")]
    public async Task Pause_reaches_the_restorer()
    {
        _gateway.Assignments = [Secondary(paused: true)];
        await Loop().RunOnceAsync(_gateway, default);
        Assert.True(Assert.Single(_restorer.Runs).Paused);
    }

    [Fact, Trait("Req", "RF091")]
    public async Task Rejections_are_kept_until_the_bim_receives_them()
    {
        _gateway.Assignments = [Secondary()];
        var loop = Loop();
        await loop.RunOnceAsync(_gateway, default);
        _gateway.Down = true;
        _restorer.NextOperations.Enqueue(new SyncOperationReport("FiadoDigital", "Rejected", "x.trn", null, null, null, false, "SHA-256 divergente", DateTimeOffset.UtcNow));
        await loop.RunOnceAsync(_gateway, default);

        _gateway.Down = false;
        await loop.RunOnceAsync(_gateway, default);
        await loop.RunOnceAsync(_gateway, default);

        Assert.Equal(1, _gateway.Reports.Sum(r => r.Operations.Count(o => o.Type == "Rejected")));
    }

    [Fact, Trait("Req", "RF085")]
    public async Task Primary_ships_to_every_destination()
    {
        var d1 = Path.Combine(_dst, "sql02");
        var d2 = Path.Combine(_dst, "sql03");
        _source.Backups["FiadoDigital"] = [await Files.BackupAsync(_src, "FiadoDigital", "F_FULL.bak", 1, 10, "Full")];
        _gateway.Assignments = [new SyncAssignment(Group, "G", "Primary", ["FiadoDigital"], [d1, d2], false, 30)];

        await Loop().RunOnceAsync(_gateway, default);

        Assert.True(File.Exists(Path.Combine(d1, "FiadoDigital", "F_FULL.bak.json")));
        Assert.True(File.Exists(Path.Combine(d2, "FiadoDigital", "F_FULL.bak.json")));
        Assert.Empty(_restorer.Runs);
        Assert.Empty(_gateway.Reports);
    }

    [Fact]
    public async Task Without_bim_and_without_cache_nothing_happens()
    {
        _gateway.Down = true;
        await Loop().RunOnceAsync(_gateway, default);
        Assert.Empty(_restorer.Runs);
    }

    public void Dispose()
    {
        foreach (var d in new[] { _state, _src, _dst }) try { Directory.Delete(d, true); } catch (IOException) { }
    }
}
