using System.Security.Cryptography;
using Bonomi.BIM.Agent.SqlServer;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

[Collection(SqlServerCollection.Name)]
[Trait("Category", "SqlServer")]
public sealed class SqlServerAgentTests(SqlServerFixture sql)
{
    private SqlBackupExecutor Executor() => new(sql.ConnectionString, SqlServerFixture.ServerBackupDirectory, sql.LocalBackupDirectory);

    private static string Unique(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..20];

    [Fact, Trait("Req", "RF050")]
    public async Task Monitor_reports_express_edition_and_user_databases()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Mon"));

        var list = await new SqlServerMonitor(sql.ConnectionString).CollectAsync(default);

        var report = Assert.Single(list, d => d.Name == db);
        Assert.Equal(4, report.EngineEdition);
        Assert.Contains("Express", report.Edition);
        Assert.StartsWith("16.", report.Version);
        Assert.Equal("ONLINE", report.State);
        Assert.Equal("FULL", report.RecoveryModel);
        Assert.True(report.DataSizeBytes > 0);
        Assert.True(report.LogSizeBytes > 0);
        Assert.DoesNotContain(list, d => d.Name is "master" or "tempdb" or "model" or "msdb");
    }

    [Fact, Trait("Req", "RF064")]
    public async Task Full_backup_with_checksum_is_verified_hashed_and_has_lsns()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Full"));

        var r = await Executor().BackupAsync(db, SqlBackupKind.Full, default);

        Assert.True(r.Succeeded, r.Error);
        Assert.Equal("Full", r.BackupType);
        Assert.EndsWith(".bak", r.FileName);
        Assert.StartsWith($"{SqlServerFixture.ServerBackupDirectory}/{db}/", r.FilePath);
        Assert.True(r.LastLsn > r.FirstLsn);
        Assert.NotNull(r.BackupSetUuid);
        Assert.NotNull(r.RecoveryForkId);
        Assert.True(r.SizeBytes > 0);
        var local = Path.Combine(sql.LocalBackupDirectory, db, r.FileName!);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(local))), r.Sha256);
    }

    [Fact, Trait("Req", "RF066")]
    public async Task Consecutive_log_backups_form_a_continuous_lsn_chain()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Log"));
        var exec = Executor();
        var full = await exec.BackupAsync(db, SqlBackupKind.Full, default);
        await sql.ExecAsync(db, "CREATE TABLE t (id int); INSERT t VALUES (1);");
        var log1 = await exec.BackupAsync(db, SqlBackupKind.Log, default);
        await sql.ExecAsync(db, "INSERT t VALUES (2);");
        var log2 = await exec.BackupAsync(db, SqlBackupKind.Log, default);

        Assert.True(log1.Succeeded, log1.Error);
        Assert.True(log2.Succeeded, log2.Error);
        Assert.Equal("TransactionLog", log1.BackupType);
        Assert.EndsWith(".trn", log1.FileName);
        // Regras da SDD §14.5, conferidas contra o SQL Server de verdade.
        Assert.True(log1.FirstLsn <= full.LastLsn && full.LastLsn < log1.LastLsn);
        Assert.Equal(log1.LastLsn, log2.FirstLsn);
        Assert.Equal(full.RecoveryForkId, log1.RecoveryForkId);
        Assert.NotEqual(log1.FileName, log2.FileName);
    }

    [Fact]
    public async Task Log_backup_of_simple_recovery_database_fails_with_message()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Simple"), "SIMPLE");

        var r = await Executor().BackupAsync(db, SqlBackupKind.Log, default);

        Assert.False(r.Succeeded);
        Assert.Contains("SIMPLE", r.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("naoexiste")]
    [InlineData("x]; DROP DATABASE master; --")]
    public async Task Unknown_or_malicious_database_name_is_refused_without_running_backup(string name)
    {
        var r = await Executor().BackupAsync(name, SqlBackupKind.Full, default);
        Assert.False(r.Succeeded);
        Assert.Contains("não encontrado", r.Error);
    }

    [Fact]
    public async Task Database_names_with_brackets_are_escaped()
    {
        var db = await sql.CreateDatabaseAsync("Fiado]Teste");
        var r = await Executor().BackupAsync(db, SqlBackupKind.Full, default);
        Assert.True(r.Succeeded, r.Error);
    }

    [Fact, Trait("Req", "RF067")]
    public async Task Last_backups_are_read_from_msdb_after_restart()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Hist"));
        await Executor().BackupAsync(db, SqlBackupKind.Full, default);

        var last = await Executor().GetLastBackupsAsync(db, default);

        Assert.NotNull(last.Full);
        Assert.Null(last.Log);
    }

    [Fact]
    public async Task Last_backups_are_found_even_while_auto_close_has_the_database_closed()
    {
        // Express cria bancos com AUTO_CLOSE ligado: fechado, sys.database_recovery_status devolve database_guid NULL
        // e a consulta perdia o completo (falha intermitente no CI do PR #18).
        var db = await sql.CreateDatabaseAsync(Unique("Fechado"));
        await sql.ExecAsync("master", $"ALTER DATABASE [{db}] SET AUTO_CLOSE ON");
        for (var i = 0; i < 10; i++)
        {
            // Logo depois do backup o SQL Server está fechando o banco: é a janela em que o guid some.
            Assert.True((await Executor().BackupAsync(db, i == 0 ? SqlBackupKind.Full : SqlBackupKind.Log, default)).Succeeded);
            Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
            var last = await Executor().GetLastBackupsAsync(db, default);
            Assert.True(last.Full is not null, $"tentativa {i + 1}: completo não encontrado");
        }
    }

    [Fact, Trait("CT", "CT019")]
    public async Task Last_backups_ignore_an_earlier_incarnation_so_a_promoted_replica_takes_its_own_full()
    {
        // Depois de reconstruído e promovido, o banco é outra encarnação (database_guid novo): os completos antigos do
        // msdb não servem de base para a cadeia nem para o teste de restauração, então o agendador pede um completo já.
        var db = await sql.CreateDatabaseAsync(Unique("Inc"));
        var full = await Executor().BackupAsync(db, SqlBackupKind.Full, default);
        Assert.True(full.Succeeded, full.Error);
        await sql.ExecAsync("master", $"DROP DATABASE [{db}]");
        await new Sync.SqlRestoreExecutor(sql.ConnectionString).RestoreFullAsync(db, Executor().ServerPathOf(db, full.FileName!), default);
        await sql.ExecAsync("master", $"RESTORE DATABASE [{db}] WITH RECOVERY");

        var last = await Executor().GetLastBackupsAsync(db, default);

        Assert.Null(last.Full);
        Assert.Equal([SqlBackupKind.Full], BackupScheduler.Due(new BackupPolicy(new TimeOnly(2, 0), 30), "FULL", last, DateTimeOffset.UtcNow));
    }

    [Fact, Trait("Req", "RF065")]
    public async Task Differential_and_monthly_copy_only_backups_are_recorded_apart_from_the_chain()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Dif"));
        var exec = Executor();
        var full = await exec.BackupAsync(db, SqlBackupKind.Full, default);
        Assert.True(full.Succeeded, full.Error);
        await sql.ExecAsync(db, "CREATE TABLE t (id int); INSERT t VALUES (1);");
        await Task.Delay(1100); // o msdb guarda segundos

        var diff = await exec.BackupAsync(db, SqlBackupKind.Differential, default);
        var monthly = await exec.BackupAsync(db, SqlBackupKind.Monthly, default);

        Assert.True(diff.Succeeded, diff.Error);
        Assert.Equal("Differential", diff.BackupType);
        Assert.Contains("_DIFF_", diff.FileName);
        Assert.True(monthly.Succeeded, monthly.Error);
        Assert.Equal("Monthly", monthly.BackupType);
        Assert.Contains("_MONTHLY_", monthly.FileName);
        var last = await exec.GetLastBackupsAsync(db, default);
        Assert.NotNull(last.Differential);
        Assert.NotNull(last.Monthly);
        Assert.Equal(full.FinishedAt, last.Full); // o COPY_ONLY não conta como completo da cadeia
        var shippable = await exec.ListShippableAsync(db, default);
        Assert.DoesNotContain(shippable, b => b.Manifest.FileName == monthly.FileName || b.Manifest.FileName == diff.FileName);
    }

    [Fact, Trait("Req", "RF072")]
    public async Task Retention_deletes_only_what_the_planner_allows()
    {
        var db = await sql.CreateDatabaseAsync(Unique("Ret"));
        var exec = Executor();
        var oldFull = await exec.BackupAsync(db, SqlBackupKind.Full, default);
        var oldLog = await exec.BackupAsync(db, SqlBackupKind.Log, default);
        await Task.Delay(1100); // o msdb guarda segundos
        var newFull = await exec.BackupAsync(db, SqlBackupKind.Full, default);
        var newLog = await exec.BackupAsync(db, SqlBackupKind.Log, default);

        var files = await exec.ListLocalBackupsAsync(db, default);
        Assert.Equal(4, files.Count);
        // "agora" daqui a 2 dias, retenção de logs de 1 dia e de completos de 1 dia: âncora = completo novo
        var policy = new BackupPolicy(new TimeOnly(2, 0), 30) { LogRetentionDays = 1, FullRetentionDays = 1 };
        var deleted = await exec.ApplyRetentionAsync(db, policy, DateTimeOffset.UtcNow.AddDays(2), default);

        Assert.Equal(new[] { oldFull.FileName, oldLog.FileName }.Order(), deleted.Select(Path.GetFileName).Order());
        Assert.False(File.Exists(exec.LocalPathOf(oldFull)));
        Assert.False(File.Exists(exec.LocalPathOf(oldLog)));
        Assert.True(File.Exists(exec.LocalPathOf(newFull)));
        Assert.True(File.Exists(exec.LocalPathOf(newLog)));
    }

    [Fact, Trait("Req", "D56")]
    public async Task Full_backups_made_outside_the_agent_folder_are_not_the_chain_base()
    {
        // Acronis / plano de manutenção: completo fora da pasta do BIM. O BIM não tem o arquivo, então não pode ser base.
        var db = await sql.CreateDatabaseAsync(Unique("Externo"));
        await sql.ExecAsync("master", $"BACKUP DATABASE [{db}] TO DISK = '/var/opt/mssql/data/{db}_externo.bak' WITH INIT");

        var last = await Executor().GetLastBackupsAsync(db, default);
        Assert.Null(last.Full);

        var own = await Executor().BackupAsync(db, SqlBackupKind.Full, default);
        Assert.True(own.Succeeded, own.Error);
        await sql.ExecAsync("master", $"BACKUP DATABASE [{db}] TO DISK = '/var/opt/mssql/data/{db}_externo.bak' WITH INIT");

        last = await Executor().GetLastBackupsAsync(db, default);
        Assert.InRange((last.Full!.Value - own.FinishedAt).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    [Fact, Trait("Req", "D57")]
    public async Task Login_without_sysadmin_can_back_up_because_the_agent_creates_the_folder()
    {
        // xp_create_subdir exige sysadmin mesmo com GRANT (achado da instalação real no SRV-1).
        var db = await sql.CreateDatabaseAsync(Unique("Minimo"));
        var login = Unique("bim_min");
        const string password = "Bim!Minimo-Senha-2026";
        await sql.ExecAsync("master", $"""
            CREATE LOGIN [{login}] WITH PASSWORD = '{password}', CHECK_POLICY = OFF;
            ALTER SERVER ROLE dbcreator ADD MEMBER [{login}];
            GRANT VIEW SERVER STATE TO [{login}];
            GRANT VIEW ANY DEFINITION TO [{login}];
            """);
        await sql.ExecAsync("msdb", $"CREATE USER [{login}] FOR LOGIN [{login}]; ALTER ROLE db_datareader ADD MEMBER [{login}];");
        await sql.ExecAsync(db, $"CREATE USER [{login}] FOR LOGIN [{login}]; ALTER ROLE db_backupoperator ADD MEMBER [{login}];");
        var cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(sql.ConnectionString) { UserID = login, Password = password }.ConnectionString;
        var exec = new SqlBackupExecutor(cs, SqlServerFixture.ServerBackupDirectory, sql.LocalBackupDirectory);

        var full = await exec.BackupAsync(db, SqlBackupKind.Full, default);
        var log = await exec.BackupAsync(db, SqlBackupKind.Log, default);

        Assert.True(full.Succeeded, full.Error);
        Assert.True(log.Succeeded, log.Error);
        Assert.True(File.Exists(exec.LocalPathOf(full)));
    }
}
