using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Failover;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>Duas instâncias reais (SQL-01 e SQL-02), cada uma com sua pasta de backup montada, como no laboratório.</summary>
public sealed class SqlServerPairFixture : IAsyncLifetime
{
    public SqlServerFixture A { get; } = new();
    public SqlServerFixture B { get; } = new();
    public Task InitializeAsync() => Task.WhenAll(A.InitializeAsync(), B.InitializeAsync());
    public Task DisposeAsync() => Task.WhenAll(A.DisposeAsync(), B.DisposeAsync());
}

[CollectionDefinition(Name)]
public sealed class SqlServerPairCollection : ICollectionFixture<SqlServerPairFixture>
{
    public const string Name = "sqlserver-pair";
}

/// <summary>Failover, troca planejada, fencing e reconstrução contra SQL Server real (SDD §16).</summary>
[Collection(SqlServerPairCollection.Name)]
[Trait("Category", "SqlServer")]
public sealed class FailoverSqlTests(SqlServerPairFixture pair)
{
    private const string Inbox = "inbox";

    private sealed class Node(SqlServerFixture sql)
    {
        public SqlServerFixture Sql { get; } = sql;
        public SqlBackupExecutor Backups { get; } = new(sql.ConnectionString, SqlServerFixture.ServerBackupDirectory, sql.LocalBackupDirectory);
        public string LocalInbox
        {
            get
            {
                var dir = Path.Combine(Sql.LocalBackupDirectory, Inbox);
                Directory.CreateDirectory(dir);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir, (UnixFileMode)0b111_111_111);
                return dir;
            }
        }
        public RestoreWorker Restorer => new(new SqlRestoreExecutor(Sql.ConnectionString), LocalInbox, $"{SqlServerFixture.ServerBackupDirectory}/{Inbox}");
        public FailoverActions Actions => new(new SqlFailoverExecutor(Sql.ConnectionString), Backups, new BackupShipper(), Restorer,
            async (db, ct) => { var r = await Backups.BackupAsync(db, SqlBackupKind.TailLog, ct); return (r.Succeeded, r.Error); },
            SqlServerFixture.ServerBackupDirectory);
        public SqlFailoverExecutor Failover => new(Sql.ConnectionString);

        public async Task<int> CountAsync(string db)
        {
            SqlConnection.ClearAllPools(); // o tail-log derrubou as conexões do pool (ROLLBACK IMMEDIATE)
            await using var c = new SqlConnection(new SqlConnectionStringBuilder(Sql.ConnectionString) { InitialCatalog = db }.ConnectionString);
            await c.OpenAsync();
            await using var cmd = new SqlCommand("SELECT COUNT(*) FROM t", c);
            return (int)(await cmd.ExecuteScalarAsync())!;
        }

        public async Task LogAsync(string db, int value)
        {
            SqlConnection.ClearAllPools();
            await Sql.ExecAsync(db, $"INSERT t VALUES ({value});");
            var r = await Backups.BackupAsync(db, SqlBackupKind.Log, default);
            Assert.True(r.Succeeded, r.Error);
        }

        public async Task ShipToAsync(Node target, string db)
        {
            var result = await new BackupShipper().ShipAsync(db, await Backups.ListShippableAsync(db, default), target.LocalInbox, default);
            Assert.Null(result.Error);
        }
    }

    private Node A => new(pair.A);
    private Node B => new(pair.B);
    private static string Unique() => $"Lab_{Guid.NewGuid():N}"[..16];
    private static DatabasesPayload Dbs(string db) => new([db]);

    /// <summary>Primário A com FULL + LOG, réplica B em RESTORING.</summary>
    private async Task<string> ReplicatedAsync()
    {
        var db = await pair.A.CreateDatabaseAsync(Unique());
        await pair.A.ExecAsync(db, "CREATE TABLE t (id int); INSERT t VALUES (1);");
        Assert.True((await A.Backups.BackupAsync(db, SqlBackupKind.Full, default)).Succeeded);
        await A.LogAsync(db, 2);
        await A.ShipToAsync(B, db);
        var run = await B.Restorer.RunAsync(db, db, false, default);
        Assert.Equal("RESTORING", run.Status.SqlState);
        return db;
    }

    [Fact, Trait("Req", "RF104"), Trait("Req", "RF111")]
    public async Task Planned_switchover_loses_nothing_and_the_old_primary_becomes_the_replica()
    {
        var db = await ReplicatedAsync();
        await pair.A.ExecAsync(db, "INSERT t VALUES (3);"); // ainda sem backup: só o tail-log leva

        var tail = await A.Actions.FenceAsync(new FenceCommandPayload([db], B.LocalInbox), default);
        Assert.Equal("RESTORING", (await A.Failover.GetStatusAsync(db, default))!.State);

        var applied = await B.Actions.ApplyAsync(new ApplyLogsPayload([db], tail), default);
        Assert.Equal(tail[db], applied[db].Lsn);
        await B.Actions.PromoteAsync(Dbs(db), default);
        await B.Actions.PromoteAsync(Dbs(db), default); // CT024: repetir não faz nada
        Assert.Contains("READ_WRITE", await B.Actions.ValidateAsync(Dbs(db), default));
        Assert.Equal(3, await B.CountAsync(db));

        // Sentido inverso: B envia logs e o antigo primário continua de onde o tail-log parou (redo_start_lsn).
        await B.LogAsync(db, 4);
        await B.ShipToAsync(A, db);
        var back = await A.Restorer.RunAsync(db, db, false, default);
        Assert.Null(back.Status.LastError);
        Assert.Null(back.Status.BlockReason);
        Assert.Equal("RESTORING", back.Status.SqlState);

        // Failback planejado: volta para A com as 4 linhas.
        var tail2 = await B.Actions.FenceAsync(new FenceCommandPayload([db], A.LocalInbox), default);
        await A.Actions.ApplyAsync(new ApplyLogsPayload([db], tail2), default);
        await A.Actions.PromoteAsync(Dbs(db), default);
        Assert.Equal(4, await A.CountAsync(db));
        Assert.Equal("RESTORING", (await B.Failover.GetStatusAsync(db, default))!.State);
    }

    [Fact, Trait("CT", "CT013")]
    public async Task Fenced_database_rejects_writes_even_on_open_connections()
    {
        var db = await pair.A.CreateDatabaseAsync(Unique());
        await pair.A.ExecAsync(db, "CREATE TABLE t (id int);");
        await using var open = new SqlConnection(new SqlConnectionStringBuilder(pair.A.ConnectionString) { InitialCatalog = db }.ConnectionString);
        await open.OpenAsync();

        await A.Failover.SetReadOnlyAsync(db, default);

        await Assert.ThrowsAnyAsync<SqlException>(async () =>
        {
            await using var cmd = new SqlCommand("INSERT t VALUES (1)", open);
            await cmd.ExecuteNonQueryAsync();
        });
        await Assert.ThrowsAsync<SqlException>(() => pair.A.ExecAsync(db, "INSERT t VALUES (1);"));
        Assert.True((await A.Failover.GetStatusAsync(db, default))!.ReadOnly);
    }

    [Fact, Trait("Req", "RF102")]
    public async Task Self_fence_false_alarm_returns_to_read_write()
    {
        var db = await pair.A.CreateDatabaseAsync(Unique());
        await pair.A.ExecAsync(db, "CREATE TABLE t (id int);");
        await A.Failover.SetReadOnlyAsync(db, default);
        await A.Failover.SetReadWriteAsync(db, default);
        await pair.A.ExecAsync(db, "INSERT t VALUES (1);");
        Assert.False((await A.Failover.GetStatusAsync(db, default))!.ReadOnly);
    }

    [Fact, Trait("Req", "RF110"), Trait("CT", "CT016")]
    public async Task Unplanned_failover_then_rebuild_preserves_the_divergent_copy_and_resyncs()
    {
        var db = await ReplicatedAsync();
        await pair.A.ExecAsync(db, "INSERT t VALUES (99);"); // transação que nunca chegou à réplica

        // A "caiu": B aplica o que tem e assume.
        await B.Actions.ApplyAsync(new ApplyLogsPayload([db], null), default);
        await B.Actions.PromoteAsync(Dbs(db), default);
        Assert.Equal(2, await B.CountAsync(db));
        await A.Failover.SetReadOnlyAsync(db, default); // fencing ao voltar (CT013)

        // Reconstrução de A a partir de B.
        var preserved = await A.Actions.PreserveAndDropAsync(Dbs(db), default);
        Assert.Contains("preserved", preserved);
        Assert.Contains("já removido", await A.Actions.PreserveAndDropAsync(Dbs(db), default));
        Assert.Single(Directory.GetFiles(Path.Combine(pair.A.LocalBackupDirectory, "preserved"), $"{db}_DIVERGENTE_*.bak"));

        Assert.True((await B.Backups.BackupAsync(db, SqlBackupKind.Full, default)).Succeeded);
        await B.LogAsync(db, 3);
        await B.ShipToAsync(A, db);
        var run = await A.Restorer.RunAsync(db, db, false, default);
        Assert.Null(run.Status.LastError);
        Assert.Equal("RESTORING", run.Status.SqlState);

        // Volta planejada para A sem perder nada.
        var tail = await B.Actions.FenceAsync(new FenceCommandPayload([db], A.LocalInbox), default);
        await A.Actions.ApplyAsync(new ApplyLogsPayload([db], tail), default);
        await A.Actions.PromoteAsync(Dbs(db), default);
        Assert.Equal(3, await A.CountAsync(db));
    }
}
