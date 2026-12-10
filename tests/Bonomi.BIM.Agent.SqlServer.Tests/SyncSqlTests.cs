using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>
/// Restore contínuo contra SQL Server real (SDD §15.4). A mesma instância faz o papel de primário (banco de origem)
/// e de secundário (banco de destino com outro nome), com a pasta de entrada dentro do diretório montado.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "SqlServer")]
public sealed class SyncSqlTests(SqlServerFixture sql)
{
    private readonly string _inboxName = $"inbox-{Guid.NewGuid():N}";
    private string LocalInbox => Path.Combine(sql.LocalBackupDirectory, _inboxName);
    private string ServerInbox => $"{SqlServerFixture.ServerBackupDirectory}/{_inboxName}";

    private SqlBackupExecutor Backups() => new(sql.ConnectionString, SqlServerFixture.ServerBackupDirectory, sql.LocalBackupDirectory);
    private RestoreWorker Worker() => new(new SqlRestoreExecutor(sql.ConnectionString), LocalInbox, ServerInbox);
    private static string Unique(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..20];

    private async Task<ShipResult> ShipAsync(string db)
    {
        Directory.CreateDirectory(LocalInbox);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(LocalInbox, (UnixFileMode)0b111_111_111);
        return await new BackupShipper().ShipAsync(db, await Backups().ListShippableAsync(db, default), LocalInbox, default);
    }

    private async Task<(string Source, string Target)> SourceWithFullAsync()
    {
        var src = await sql.CreateDatabaseAsync(Unique("Src"));
        await sql.ExecAsync(src, "CREATE TABLE t (id int); INSERT t VALUES (1);");
        Assert.True((await Backups().BackupAsync(src, SqlBackupKind.Full, default)).Succeeded);
        return (src, Unique("Rep"));
    }

    private async Task<Contracts.Agents.BackupReport> LogAsync(string db, int value)
    {
        await sql.ExecAsync(db, $"INSERT t VALUES ({value});");
        var r = await Backups().BackupAsync(db, SqlBackupKind.Log, default);
        Assert.True(r.Succeeded, r.Error);
        return r;
    }

    [Fact, Trait("Req", "RF083"), Trait("Req", "RF088")]
    public async Task Initializes_with_norecovery_and_applies_logs_in_lsn_order()
    {
        var (src, target) = await SourceWithFullAsync();
        await LogAsync(src, 2);
        var log2 = await LogAsync(src, 3);
        var shipped = await ShipAsync(src);
        Assert.Null(shipped.Error);
        Assert.Equal(3, shipped.Shipped);
        Assert.True(File.Exists(Path.Combine(LocalInbox, src, log2.FileName! + ".json")));

        var run = await Worker().RunAsync(src, target, paused: false, default);

        Assert.Null(run.Status.BlockReason);
        Assert.Null(run.Status.LastError);
        Assert.Equal("RESTORING", run.Status.SqlState);
        Assert.Equal(log2.LastLsn, run.Status.RestoredLsn);
        Assert.Equal(log2.FinishedAt, run.Status.LastRestoredBackupFinishedAt);
        Assert.Equal(0, run.Status.PendingFiles);
        Assert.Single(run.Operations, o => o.Type == "Initialize");
        Assert.Equal(2, run.Operations.Count(o => o.Type == "Restore" && o.Succeeded));
        Assert.All(run.Operations, o => Assert.Equal(src, o.DatabaseName));
    }

    [Fact, Trait("CT", "CT010")]
    public async Task Running_again_does_not_restore_twice_and_shipping_again_sends_nothing()
    {
        var (src, target) = await SourceWithFullAsync();
        await LogAsync(src, 2);
        await ShipAsync(src);
        var first = await Worker().RunAsync(src, target, false, default);

        Assert.Equal(0, (await ShipAsync(src)).Shipped);
        var second = await Worker().RunAsync(src, target, false, default);

        Assert.Equal(first.Status.RestoredLsn, second.Status.RestoredLsn);
        Assert.Equal(first.Operations.Count, second.Operations.Count);
    }

    [Fact, Trait("CT", "CT012")]
    public async Task A_new_worker_continues_from_the_position_recorded_by_sql_server()
    {
        var (src, target) = await SourceWithFullAsync();
        await LogAsync(src, 2);
        await ShipAsync(src);
        await Worker().RunAsync(src, target, false, default);

        var log2 = await LogAsync(src, 3);
        await ShipAsync(src);
        var run = await Worker().RunAsync(src, target, false, default); // agente "reiniciado": nada em memória

        Assert.Equal(log2.LastLsn, run.Status.RestoredLsn);
        Assert.Null(run.Status.LastError);
    }

    [Fact, Trait("CT", "CT008"), Trait("Req", "RF091")]
    public async Task Corrupted_file_is_rejected_then_shipped_again_and_applied()
    {
        var (src, target) = await SourceWithFullAsync();
        await ShipAsync(src);
        var init = await Worker().RunAsync(src, target, false, default);
        var log = await LogAsync(src, 2);
        await ShipAsync(src);
        var shippedFile = Path.Combine(LocalInbox, src, log.FileName!);
        var bytes = await File.ReadAllBytesAsync(shippedFile);
        bytes[bytes.Length / 2] ^= 0xFF;
        await File.WriteAllBytesAsync(shippedFile, bytes);

        var rejected = await Worker().RunAsync(src, target, false, default);

        Assert.Equal(init.Status.RestoredLsn, rejected.Status.RestoredLsn);
        var op = Assert.Single(rejected.Operations, o => o.Type == "Rejected");
        Assert.Equal(log.FileName, op.FileName);
        Assert.Contains("SHA-256", op.Message);
        Assert.True(File.Exists(Path.Combine(LocalInbox, src, "rejected", log.FileName!)));
        Assert.False(File.Exists(shippedFile));

        Assert.Equal(1, (await ShipAsync(src)).Shipped); // o primário reenvia o que falta
        var repaired = await Worker().RunAsync(src, target, false, default);
        Assert.Equal(log.LastLsn, repaired.Status.RestoredLsn);
    }

    [Fact, Trait("CT", "CT009"), Trait("Req", "RF087")]
    public async Task Missing_intermediate_log_blocks_the_chain_after_the_gap()
    {
        var (src, target) = await SourceWithFullAsync();
        var log1 = await LogAsync(src, 2);
        var log2 = await LogAsync(src, 3);
        await LogAsync(src, 4);
        await ShipAsync(src);
        File.Delete(Path.Combine(LocalInbox, src, log2.FileName! + ".json"));
        File.Delete(Path.Combine(LocalInbox, src, log2.FileName!));

        var run = await Worker().RunAsync(src, target, false, default);

        Assert.Equal(log1.LastLsn, run.Status.RestoredLsn);
        Assert.Equal(ReplicaBlockReasons.MissingLog, run.Status.BlockReason);
        Assert.Equal(1, run.Status.PendingFiles);
    }

    [Fact, Trait("CT", "CT017"), Trait("Req", "RF087")]
    public async Task A_newer_full_backup_reinitializes_a_replica_whose_chain_is_broken()
    {
        // Suíte de desastre (sprint 8): a réplica começou por um completo antigo e a lacuna nunca vai ser preenchida
        // (o log não chega mais). Quando chega um completo mais novo, ela recomeça por ele.
        var (src, target) = await SourceWithFullAsync();
        await LogAsync(src, 2);
        var gone = await LogAsync(src, 3);
        await LogAsync(src, 4);
        var withoutGone = async () => (await Backups().ListShippableAsync(src, default)).Where(b => b.Manifest.FileName != gone.FileName).ToList();
        Directory.CreateDirectory(LocalInbox);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(LocalInbox, (UnixFileMode)0b111_111_111);
        await new BackupShipper().ShipAsync(src, await withoutGone(), LocalInbox, default);
        var broken = await Worker().RunAsync(src, target, false, default);
        Assert.Equal(ReplicaBlockReasons.MissingLog, broken.Status.BlockReason);

        Assert.True((await Backups().BackupAsync(src, SqlBackupKind.Full, default)).Succeeded);
        var after = await LogAsync(src, 5);
        await new BackupShipper().ShipAsync(src, await withoutGone(), LocalInbox, default);
        var healed = await Worker().RunAsync(src, target, false, default);

        Assert.Null(healed.Status.BlockReason);
        Assert.Null(healed.Status.LastError);
        Assert.Equal("RESTORING", healed.Status.SqlState);
        Assert.Equal(after.LastLsn, healed.Status.RestoredLsn);
    }

    [Fact, Trait("Req", "RF097")]
    public async Task Never_restores_over_an_online_database()
    {
        var (src, _) = await SourceWithFullAsync();
        await ShipAsync(src);
        var existing = await sql.CreateDatabaseAsync(Unique("Prod"));

        var run = await Worker().RunAsync(src, existing, false, default);

        Assert.Equal(ReplicaBlockReasons.DatabaseOnline, run.Status.BlockReason);
        Assert.Equal("ONLINE", run.Status.SqlState);
        Assert.DoesNotContain(run.Operations, o => o.Type is "Initialize" or "Restore");
    }

    [Fact, Trait("Req", "RF092")]
    public async Task Paused_replica_applies_nothing_but_counts_pending()
    {
        var (src, target) = await SourceWithFullAsync();
        await ShipAsync(src);
        await Worker().RunAsync(src, target, false, default);
        await LogAsync(src, 2);
        await ShipAsync(src);

        var paused = await Worker().RunAsync(src, target, paused: true, default);

        Assert.Equal(1, paused.Status.PendingFiles);
        Assert.DoesNotContain(paused.Operations, o => o.Type == "Restore");
    }

    [Fact]
    public async Task Without_a_full_backup_the_replica_waits()
    {
        var src = await sql.CreateDatabaseAsync(Unique("Src"));

        var run = await Worker().RunAsync(src, Unique("Rep"), false, default);

        Assert.Equal(ReplicaBlockReasons.NoFullBackup, run.Status.BlockReason);
        Assert.Null(run.Status.RestoredLsn);
        Assert.Equal("", run.Status.SqlState);
    }
}
