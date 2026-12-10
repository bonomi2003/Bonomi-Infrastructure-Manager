using Bonomi.BIM.Agent.SqlServer.Sync;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>CT019: restaurar o backup em banco isolado, conferir com CHECKDB e apagar (SDD §18.4).</summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "SqlServer")]
public sealed class RestoreTestSqlTests(SqlServerFixture sql)
{
    private SqlBackupExecutor Backups() => new(sql.ConnectionString, SqlServerFixture.ServerBackupDirectory, sql.LocalBackupDirectory);
    private RestoreTester Tester() => new(sql.ConnectionString, Backups());
    private static string Unique(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..20];

    private async Task<int> ScalarAsync(string query)
    {
        await using var c = new SqlConnection(sql.ConnectionString);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(query, c);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    [Fact, Trait("Req", "CT019")]
    public async Task Restores_full_and_logs_into_isolated_database_checks_and_drops_it()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Rt"));
        await sql.ExecAsync(db, "CREATE TABLE t (id int); INSERT t VALUES (1);");
        Assert.True((await Backups().BackupAsync(db, SqlBackupKind.Full, default)).Succeeded);
        await sql.ExecAsync(db, "INSERT t VALUES (2);");
        Assert.True((await Backups().BackupAsync(db, SqlBackupKind.Log, default)).Succeeded);
        await sql.ExecAsync(db, "INSERT t VALUES (3);");
        var lastLog = await Backups().BackupAsync(db, SqlBackupKind.Log, default);
        Assert.True(lastLog.Succeeded);

        var report = await Tester().RunAsync(db, default);

        Assert.True(report.Succeeded, report.Error);
        Assert.Equal(2, report.LogsApplied);
        Assert.Equal("OK", report.CheckDb);
        Assert.Equal(3, report.Rows);
        Assert.Equal(lastLog.FinishedAt.ToUnixTimeSeconds(), report.RecoveryPoint!.Value.ToUnixTimeSeconds(), 2.0);
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM sys.databases WHERE name = '{RestoreTester.TargetName(db)}'"));
        Assert.Equal(3, await ScalarAsync($"SELECT COUNT(*) FROM [{db}].dbo.t")); // produção intacta
    }

    [Fact, Trait("Req", "CT019")]
    public async Task Fails_clearly_without_full_backup_and_leaves_nothing_behind()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Rt"));
        var report = await Tester().RunAsync(db, default);
        Assert.False(report.Succeeded);
        Assert.Contains("backup completo", report.Error);
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM sys.databases WHERE name = '{RestoreTester.TargetName(db)}'"));
    }

    [Fact]
    public void Target_name_is_bounded_and_distinct()
    {
        Assert.Equal("LabDb__bim_restoretest", RestoreTester.TargetName("LabDb"));
        Assert.True(RestoreTester.TargetName(new string('x', 128)).Length <= 128);
    }
}
