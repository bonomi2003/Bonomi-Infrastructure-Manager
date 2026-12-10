using Bonomi.BIM.Agent.SqlServer.Sync;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>Restauração a ponto no tempo em banco novo, com SQL Server real (RF074, SDD §20.3).</summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "SqlServer"), Trait("Req", "RF074")]
public sealed class PointInTimeSqlTests(SqlServerFixture sql)
{
    private SqlBackupExecutor Backups() => new(sql.ConnectionString, SqlServerFixture.ServerBackupDirectory, sql.LocalBackupDirectory);
    private PointInTimeRestorer Restorer() => new(sql.ConnectionString, Backups());
    private static string Unique(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..20];

    private async Task<T> ScalarAsync<T>(string query)
    {
        await using var c = new SqlConnection(sql.ConnectionString);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(query, c);
        return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T));
    }

    private Task<DateTime> ServerUtcAsync() => ScalarAsync<DateTime>("SELECT SYSUTCDATETIME()");
    private static DateTimeOffset Utc(DateTime t) => new(DateTime.SpecifyKind(t, DateTimeKind.Utc));

    [Fact]
    public async Task Rows_before_the_point_exist_and_rows_after_do_not()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Pit"));
        await sql.ExecAsync(db, "CREATE TABLE t (id int); INSERT t VALUES (1);");
        var full = await Backups().BackupAsync(db, SqlBackupKind.Full, default);
        await sql.ExecAsync(db, "INSERT t VALUES (2);");
        await Task.Delay(1100);
        var point = Utc(await ServerUtcAsync());
        await Task.Delay(1100);
        await sql.ExecAsync(db, "INSERT t VALUES (3);");
        var log = await Backups().BackupAsync(db, SqlBackupKind.Log, default);
        var target = db + "_pit";

        var report = await Restorer().RunAsync(new PointInTimeRequest(db, target, point,
            [new(full.FileName!, "Full"), new(log.FileName!, "TransactionLog")]), default);

        Assert.True(report.Succeeded, report.Error);
        Assert.Equal("OK", report.CheckDb);
        Assert.Equal(2, report.FilesRestored);
        Assert.Equal(2, await ScalarAsync<int>($"SELECT COUNT(*) FROM [{target}].dbo.t"));
        Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM [{target}].dbo.t WHERE id = 3"));
        Assert.Equal(3, await ScalarAsync<int>($"SELECT COUNT(*) FROM [{db}].dbo.t")); // produção intacta
        Assert.Equal("ONLINE", await ScalarAsync<string>($"SELECT state_desc FROM sys.databases WHERE name = '{target}'"));
    }

    [Fact]
    public async Task Differential_is_restored_between_full_and_logs()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Pit"));
        await sql.ExecAsync(db, "CREATE TABLE t (id int); INSERT t VALUES (1);");
        var full = await Backups().BackupAsync(db, SqlBackupKind.Full, default);
        await sql.ExecAsync(db, "INSERT t VALUES (2);");
        var diff = await Backups().BackupAsync(db, SqlBackupKind.Differential, default);
        Assert.True(diff.Succeeded, diff.Error);
        await sql.ExecAsync(db, "INSERT t VALUES (3);");
        var log = await Backups().BackupAsync(db, SqlBackupKind.Log, default);
        var target = db + "_pit";

        var report = await Restorer().RunAsync(new PointInTimeRequest(db, target, null,
            [new(full.FileName!, "Full"), new(diff.FileName!, "Differential"), new(log.FileName!, "TransactionLog")]), default);

        Assert.True(report.Succeeded, report.Error);
        Assert.Equal(3, await ScalarAsync<int>($"SELECT COUNT(*) FROM [{target}].dbo.t"));
    }

    [Fact]
    public async Task Existing_target_is_refused_and_left_untouched()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Pit"));
        var other = await sql.CreateDatabaseAsync(Unique("Other"));
        await sql.ExecAsync(other, "CREATE TABLE keep (id int); INSERT keep VALUES (42);");
        var full = await Backups().BackupAsync(db, SqlBackupKind.Full, default);

        var report = await Restorer().RunAsync(new PointInTimeRequest(db, other, null, [new(full.FileName!, "Full")]), default);

        Assert.False(report.Succeeded);
        Assert.Contains("já existe", report.Error);
        Assert.Equal(42, await ScalarAsync<int>($"SELECT id FROM [{other}].dbo.keep"));
    }

    [Fact]
    public async Task Missing_file_fails_before_restoring_and_partial_database_is_dropped_on_error()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Pit"));
        var full = await Backups().BackupAsync(db, SqlBackupKind.Full, default);
        var target = db + "_pit";

        var missing = await Restorer().RunAsync(new PointInTimeRequest(db, target, null,
            [new(full.FileName!, "Full"), new("nao_existe.trn", "TransactionLog")]), default);
        Assert.False(missing.Succeeded);
        Assert.Contains("nao_existe.trn", missing.Error);

        // Log fora de ordem (pula o primeiro): o SQL recusa no meio e o banco parcial é apagado.
        await sql.ExecAsync(db, "CREATE TABLE t (id int);");
        await Backups().BackupAsync(db, SqlBackupKind.Log, default);
        await sql.ExecAsync(db, "INSERT t VALUES (1);");
        var second = await Backups().BackupAsync(db, SqlBackupKind.Log, default);
        var broken = await Restorer().RunAsync(new PointInTimeRequest(db, target, null,
            [new(full.FileName!, "Full"), new(second.FileName!, "TransactionLog")]), default);
        Assert.False(broken.Succeeded);
        Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM sys.databases WHERE name = '{target}'"));
    }

    [Theory]
    [InlineData("Prod", "Prod", "mesmo nome")]
    [InlineData("Prod", "bad;name", "inválido")]
    [InlineData("Prod", "Prod_pit", "caminho")]
    public async Task Invalid_requests_are_refused_without_touching_sql(string source, string target, string error)
    {
        var files = error == "caminho" ? new List<PointInTimeFile> { new("../etc/passwd", "Full") } : [new("a.bak", "Full")];
        var report = await new PointInTimeRestorer("Server=nao-usado", Backups()).RunAsync(new PointInTimeRequest(source, target, null, files), default);
        Assert.False(report.Succeeded);
        Assert.Contains(error, report.Error);
    }
}
