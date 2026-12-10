using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>Sprint 15 (SDD §25) contra um SQL Server Express real: opções, bloqueio, consulta pesada, deadlock e banco novo.</summary>
[Collection(SqlServerCollection.Name)]
[Trait("Module", "MOD-06")]
public sealed class SqlDiagnosticsSqlTests(SqlServerFixture sql)
{
    private SqlDatabaseTools Tools => new(sql.ConnectionString);

    private async Task<SqlConnection> OpenAsync(string db)
    {
        var c = new SqlConnection(new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = db, Pooling = false }.ConnectionString);
        await c.OpenAsync();
        return c;
    }

    private static async Task ExecAsync(SqlConnection c, string text, SqlTransaction? tx = null, int timeout = 30)
    {
        await using var cmd = new SqlCommand(text, c, tx) { CommandTimeout = timeout };
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact, Trait("Req", "RF055")]
    public async Task Auto_close_is_reported_and_fixed()
    {
        var db = await sql.CreateDatabaseAsync($"AutoClose{Guid.NewGuid():N}"[..20]);
        await sql.ExecAsync("master", $"ALTER DATABASE [{db}] SET AUTO_CLOSE ON; ALTER DATABASE [{db}] SET AUTO_SHRINK ON; ALTER DATABASE [{db}] SET PAGE_VERIFY TORN_PAGE_DETECTION;");
        var before = (await new SqlServerMonitor(sql.ConnectionString).CollectAsync(default)).Single(d => d.Name == db);
        Assert.True(before.AutoClose);
        Assert.True(before.AutoShrink);
        Assert.Equal("TORN_PAGE_DETECTION", before.PageVerify);

        var done = await Tools.FixOptionsAsync(db, default);

        var after = (await new SqlServerMonitor(sql.ConnectionString).CollectAsync(default)).Single(d => d.Name == db);
        Assert.False(after.AutoClose);
        Assert.False(after.AutoShrink);
        Assert.Equal("CHECKSUM", after.PageVerify);
        Assert.Contains("AUTO_CLOSE OFF", done);
    }

    [Fact, Trait("Req", "RF054")]
    public async Task Blocking_shows_in_the_monitor_and_in_the_chain()
    {
        var db = await sql.CreateDatabaseAsync($"Bloqueio{Guid.NewGuid():N}"[..20]);
        await sql.ExecAsync(db, "CREATE TABLE dbo.Conta (Id int PRIMARY KEY, Saldo int); INSERT dbo.Conta VALUES (1, 10);");
        await using var holder = await OpenAsync(db);
        await using var tx = (SqlTransaction)await holder.BeginTransactionAsync();
        await ExecAsync(holder, "UPDATE dbo.Conta SET Saldo = Saldo + 1 WHERE Id = 1", tx);
        await using var waiter = await OpenAsync(db);
        var blocked = ExecAsync(waiter, "UPDATE dbo.Conta SET Saldo = Saldo - 1 WHERE Id = 1 /* bim-bloqueada */", timeout: 60);
        await Task.Delay(TimeSpan.FromSeconds(3));

        var report = (await new SqlServerMonitor(sql.ConnectionString).CollectAsync(default)).Single(d => d.Name == db);
        var chain = await Tools.BlockingAsync(default);

        Assert.Equal(1, report.BlockedSessions);
        Assert.True(report.LongestBlockSeconds >= 2, $"espera {report.LongestBlockSeconds}");
        var victim = Assert.Single(chain, s => s.Text?.Contains("bim-bloqueada") == true);
        var head = Assert.Single(chain, s => s.SessionId == victim.BlockedBy);
        Assert.True(head.IsHeadBlocker);
        Assert.Equal(db, victim.Database);
        Assert.Contains("LCK_M_", victim.WaitType);

        await tx.RollbackAsync();
        await blocked;
    }

    [Fact, Trait("Req", "RF052")]
    public async Task Heavy_query_shows_in_the_top_by_cpu()
    {
        await sql.ExecAsync("master", "SELECT COUNT_BIG(*) /* bim-pesada */ FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN (SELECT TOP 5 1 x FROM sys.all_objects) c;");

        var top = await Tools.QueriesAsync("cpu", default);

        var q = Assert.Single(top, x => x.Text.Contains("bim-pesada"));
        Assert.True(q.Executions >= 1);
        Assert.True(q.TotalCpuMs > 0);
        Assert.True(top.Count <= 20);
        Assert.Equal(top.OrderByDescending(x => x.TotalCpuMs).Select(x => x.TotalCpuMs), top.Select(x => x.TotalCpuMs));
    }

    [Fact, Trait("Req", "RF053")]
    public async Task Forced_deadlock_appears_in_system_health()
    {
        var db = await sql.CreateDatabaseAsync($"Deadlock{Guid.NewGuid():N}"[..20]);
        await sql.ExecAsync(db, "CREATE TABLE dbo.A (Id int PRIMARY KEY, V int); CREATE TABLE dbo.B (Id int PRIMARY KEY, V int); INSERT dbo.A VALUES (1,0); INSERT dbo.B VALUES (1,0);");
        await using var c1 = await OpenAsync(db);
        await using var c2 = await OpenAsync(db);
        await using var t1 = (SqlTransaction)await c1.BeginTransactionAsync();
        await using var t2 = (SqlTransaction)await c2.BeginTransactionAsync();
        await ExecAsync(c1, "UPDATE dbo.A SET V = 1 WHERE Id = 1", t1);
        await ExecAsync(c2, "UPDATE dbo.B SET V = 1 WHERE Id = 1", t2);
        var first = ExecAsync(c1, "UPDATE dbo.B SET V = 2 WHERE Id = 1 /* bim-deadlock */", t1);
        await Task.Delay(500);
        var second = ExecAsync(c2, "UPDATE dbo.A SET V = 2 WHERE Id = 1 /* bim-deadlock */", t2);
        var errors = 0;
        foreach (var t in new[] { first, second })
            try { await t; } catch (SqlException ex) when (ex.Number == 1205) { errors++; }
        Assert.Equal(1, errors);

        IReadOnlyList<DeadlockReport> found = [];
        for (var i = 0; i < 30 && !found.Any(d => d.Processes.Any(p => p.Database == db)); i++)
        {
            found = await Tools.DeadlocksAsync(default);
            if (!found.Any(d => d.Processes.Any(p => p.Database == db))) await Task.Delay(1000);
        }
        var deadlock = Assert.Single(found, d => d.Processes.Any(p => p.Database == db));
        Assert.Equal(2, deadlock.Processes.Count);
        Assert.Single(deadlock.Processes, p => p.Victim);
        Assert.All(deadlock.Processes, p => Assert.Contains("bim-deadlock", p.Text));
    }

    [Fact, Trait("Req", "RF056")]
    public async Task New_database_is_created_with_safe_options()
    {
        var name = $"Novo{Guid.NewGuid():N}"[..16];

        await Tools.CreateAsync(name, "SIMPLE", "Latin1_General_CI_AI", default);

        await using var c = await OpenAsync("master");
        await using var cmd = new SqlCommand("SELECT recovery_model_desc, collation_name, is_auto_close_on, page_verify_option_desc FROM sys.databases WHERE name = @n", c);
        cmd.Parameters.AddWithValue("@n", name);
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        Assert.Equal("SIMPLE", r.GetString(0));
        Assert.Equal("Latin1_General_CI_AI", r.GetString(1));
        Assert.False(r.GetBoolean(2));
        Assert.Equal("CHECKSUM", r.GetString(3));
    }

    [Theory, Trait("Req", "RF056")]
    [InlineData("x]; DROP DATABASE master; --", "FULL", null)]
    [InlineData("master", "FULL", null)]
    [InlineData("Valido", "FULL", "Klingon_CI_AS")]
    [InlineData("Valido", "QUALQUER", null)]
    public async Task New_database_refuses_bad_input(string name, string model, string? collation)
        => await Assert.ThrowsAsync<SqlToolException>(() => Tools.CreateAsync(name, model, collation, default));

    [Fact]
    public async Task Existing_database_is_not_recreated()
    {
        var db = await sql.CreateDatabaseAsync($"Existe{Guid.NewGuid():N}"[..18]);
        var ex = await Assert.ThrowsAsync<SqlToolException>(() => Tools.CreateAsync(db, "FULL", null, default));
        Assert.Contains("já existe", ex.Message);
    }
}
