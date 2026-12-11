using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Sync;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>Réplica em RESTORING que aplica de verdade a posição dos arquivos (cabeçalho = manifesto).</summary>
internal sealed class ChainExecutor(decimal startLsn) : IRestoreExecutor
{
    public readonly Dictionary<string, BackupManifest> Headers = new(StringComparer.OrdinalIgnoreCase);
    public decimal Position { get; private set; } = startLsn;

    public Task<string?> GetDatabaseStateAsync(string database, CancellationToken ct) => Task.FromResult<string?>("RESTORING");
    public Task<RestoredPosition?> GetRestoredPositionAsync(string database, CancellationToken ct)
        => Task.FromResult<RestoredPosition?>(new RestoredPosition(Position, Guid.Empty, DateTimeOffset.UtcNow, Guid.Empty));
    public Task<BackupHeader> ReadHeaderAsync(string serverPath, CancellationToken ct)
    {
        var m = Headers[Path.GetFileName(serverPath.Replace('\\', '/'))];
        return Task.FromResult(new BackupHeader(m.DatabaseName, m.IsFull ? 1 : 2, m.FirstLsn, m.LastLsn, m.BackupSetUuid));
    }
    public Task RestoreFullAsync(string database, string serverPath, CancellationToken ct, bool replace = false)
    { Position = Headers[Path.GetFileName(serverPath)].LastLsn; return Task.CompletedTask; }
    public Task RestoreLogAsync(string database, string serverPath, CancellationToken ct)
    { Position = Headers[Path.GetFileName(serverPath)].LastLsn; return Task.CompletedTask; }
    public Task<IReadOnlyList<RestoreHistoryEntry>> ListRecentRestoresAsync(string database, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RestoreHistoryEntry>>([]);
}

/// <summary>SDD §34 (D69): o secundário apaga o que já restaurou e guarda só um marcador enquanto o primário ainda pergunta.</summary>
public sealed class InboxCleanupTests
{
    private readonly string _inbox = Files.TempDir();
    private readonly ChainExecutor _sql = new(200); // réplica já inicializada pelo completo F1
    private string Dir => Path.Combine(_inbox, "LabDb");

    private async Task<BackupManifest> Deliver(string name, decimal first, decimal last, string type = "TransactionLog")
    {
        Directory.CreateDirectory(Dir);
        var b = await Files.BackupAsync(Dir, "LabDb", name, first, last, type);
        await b.Manifest.WriteAsync(b.LocalPath + BackupManifest.Extension, default);
        _sql.Headers[name] = b.Manifest;
        return b.Manifest;
    }

    private async Task DeliverChain()
    {
        await Deliver("F1.bak", 100, 200, "Full");
        await Deliver("L2.trn", 200, 300);
        await Deliver("F3.bak", 250, 450, "Full");
        await Deliver("L4.trn", 300, 500);
        await Deliver("L5.trn", 500, 600);
        await Deliver("F7.bak", 550, 650, "Full"); // completo mais novo que a réplica ainda não alcançou
    }

    private RestoreWorker Worker() => new(_sql, _inbox, "/srv/inbox");

    private string[] Names(string pattern) => Directory.GetFiles(Dir, pattern).Select(Path.GetFileName).Order().ToArray()!;

    [Fact]
    public async Task Applied_files_are_deleted_and_only_markers_inside_the_primary_window_remain()
    {
        await DeliverChain();

        var run = await Worker().RunAsync("LabDb", "LabDb", paused: false, default);

        Assert.Null(run.Status.BlockReason);
        Assert.Equal(600, _sql.Position);
        // Dados: só o que ainda não foi aplicado.
        Assert.Equal(["F7.bak", "F7.bak.json"], Names("*").Where(n => !n.EndsWith(BackupManifest.AppliedExtension)).ToArray());
        // Marcadores: do penúltimo completo (F3) em diante, que é o que o primário ainda confere.
        Assert.Equal(["F3.bak.applied", "L4.trn.applied", "L5.trn.applied"], Names("*" + BackupManifest.AppliedExtension));
    }

    [Fact]
    public async Task A_second_run_with_nothing_new_keeps_working_without_the_deleted_files()
    {
        await DeliverChain();
        await Worker().RunAsync("LabDb", "LabDb", false, default);

        var again = await Worker().RunAsync("LabDb", "LabDb", false, default);

        Assert.Null(again.Status.BlockReason);
        Assert.Null(again.Status.LastError);
        Assert.Equal(0, again.Status.PendingFiles);
    }

    [Fact]
    public async Task Nothing_is_deleted_while_the_chain_is_blocked()
    {
        await Deliver("F1.bak", 100, 200, "Full");
        await Deliver("L2.trn", 200, 300);
        await Deliver("L9.trn", 900, 1000); // falta o log do meio

        var run = await Worker().RunAsync("LabDb", "LabDb", false, default);

        Assert.Equal(ReplicaBlockReasons.MissingLog, run.Status.BlockReason);
        Assert.Equal(6, Names("*").Length);
    }

    [Fact]
    public async Task Nothing_is_deleted_while_the_group_is_paused()
    {
        await DeliverChain();
        await Worker().RunAsync("LabDb", "LabDb", paused: true, default);
        Assert.Empty(Names("*" + BackupManifest.AppliedExtension));
        Assert.Equal(12, Names("*").Length);
    }

    [Fact]
    public async Task Folder_shipping_does_not_send_again_a_file_the_secondary_already_applied()
    {
        var src = Files.TempDir();
        var b = await Files.BackupAsync(src, "LabDb", "L2.trn", 200, 300);
        await new BackupShipper().ShipAsync("LabDb", [b], _inbox, default);
        await Deliver("F1.bak", 100, 200, "Full");
        _sql.Headers["L2.trn"] = b.Manifest;
        await Worker().RunAsync("LabDb", "LabDb", false, default);
        Assert.False(File.Exists(Path.Combine(Dir, "L2.trn")));

        var again = await new BackupShipper().ShipAsync("LabDb", [b], _inbox, default);

        Assert.Equal(0, again.Shipped);
        Assert.False(File.Exists(Path.Combine(Dir, "L2.trn")));
    }

    [Fact]
    public async Task Peer_receiver_answers_has_for_an_applied_file_and_refuses_marker_names()
    {
        var group = Guid.NewGuid();
        var sender = Guid.NewGuid();
        SyncAssignment a = new(group, "LAB", "Secondary", ["LabDb"], [], false, 10, 1, AllowedSenders: [new PeerSender(sender, "AB")]);
        var inbox = new PeerInbox(() => [a], _inbox);
        var l2 = await Deliver("L2.trn", 200, 300);
        await Deliver("F1.bak", 100, 200, "Full");
        await Worker().RunAsync("LabDb", "LabDb", false, default);
        Assert.False(File.Exists(Path.Combine(Dir, "L2.trn")));

        Assert.True(await inbox.HasAsync(group, 1, "LabDb", "L2.trn", l2.Sha256, sender, "AB", default));
        Assert.False(await inbox.HasAsync(group, 1, "LabDb", "L2.trn", new string('0', 64), sender, "AB", default));
        await Assert.ThrowsAsync<PeerRejectedException>(() =>
            inbox.HasAsync(group, 1, "LabDb", "L2.trn" + BackupManifest.AppliedExtension, l2.Sha256, sender, "AB", default));
    }
}
