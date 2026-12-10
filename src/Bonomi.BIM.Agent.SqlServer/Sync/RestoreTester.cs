using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer.Sync;

public sealed record RestoreTestReport(
    string Database, bool Succeeded, string? Error, string? FullFile, int LogsApplied, DateTimeOffset? RecoveryPoint,
    string? CheckDb, long? Rows, int DurationMs);

/// <summary>
/// Teste de restauração em ambiente isolado (CT019, SDD §18.4): último completo + logs contíguos por LSN restaurados em
/// <c>&lt;banco&gt;__bim_restoretest</c> com arquivos próprios, DBCC CHECKDB e DROP. O banco de produção não é tocado.
/// </summary>
public sealed class RestoreTester(string connectionString, SqlBackupExecutor backups)
{
    private const string Suffix = "__bim_restoretest";

    public static string TargetName(string database)
        => (database.Length + Suffix.Length > 128 ? database[..(128 - Suffix.Length)] : database) + Suffix;

    public async Task<RestoreTestReport> RunAsync(string database, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var target = TargetName(database);
        var restorer = new SqlRestoreExecutor(connectionString);
        string? fullFile = null;
        var logs = 0;
        DateTimeOffset? point = null;
        try
        {
            var chain = await backups.ListShippableAsync(database, ct);
            var full = chain.LastOrDefault(b => b.Manifest.BackupType == "Full")
                ?? throw new InvalidOperationException("Nenhum backup completo disponível para o teste.");
            fullFile = full.Manifest.FileName;
            point = full.Manifest.FinishedAt;
            var lastLsn = full.Manifest.LastLsn;
            var plan = new List<BackupManifest>();
            foreach (var log in chain.SkipWhile(b => b != full).Skip(1).Where(b => b.Manifest.BackupType == "TransactionLog").Select(b => b.Manifest))
            {
                if (log.LastLsn <= lastLsn) continue;           // já coberto pelo completo
                if (log.FirstLsn > lastLsn) break;              // lacuna: para no último ponto contíguo
                plan.Add(log);
                lastLsn = log.LastLsn;
            }

            await DropAsync(target, ct);
            await restorer.RestoreFullAsync(target, backups.ServerPathOf(database, full.Manifest.FileName), ct);
            foreach (var log in plan)
            {
                await restorer.RestoreLogAsync(target, backups.ServerPathOf(database, log.FileName), ct);
                logs++;
                point = log.FinishedAt;
            }

            await using var c = new SqlConnection(connectionString);
            await c.OpenAsync(ct);
            var q = Quote(target);
            await ExecAsync(c, $"RESTORE DATABASE {q} WITH RECOVERY", ct);
            string checkDb;
            try
            {
                await ExecAsync(c, $"DBCC CHECKDB({q}) WITH NO_INFOMSGS, ALL_ERRORMSGS", ct);
                checkDb = "OK";
            }
            catch (SqlException ex)
            {
                checkDb = ex.Message;
            }
            await using var count = new SqlCommand($"""
                SELECT ISNULL(SUM(p.rows), 0) FROM {q}.sys.partitions p JOIN {q}.sys.objects o ON o.object_id = p.object_id
                WHERE o.is_ms_shipped = 0 AND o.type = 'U' AND p.index_id IN (0, 1)
                """, c) { CommandTimeout = 600 };
            var rows = Convert.ToInt64(await count.ExecuteScalarAsync(ct));
            var ok = checkDb == "OK";
            return new RestoreTestReport(database, ok, ok ? null : $"DBCC CHECKDB: {checkDb}", fullFile, logs, point, checkDb, rows, (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException)
        {
            return new RestoreTestReport(database, false, ex.Message, fullFile, logs, point, null, null, (int)sw.ElapsedMilliseconds);
        }
        finally
        {
            try { await DropAsync(target, CancellationToken.None); } catch (SqlException) { /* tentado de novo no próximo teste */ }
        }
    }

    private async Task DropAsync(string target, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new SqlCommand($"""
            IF DB_ID(@n) IS NOT NULL
            BEGIN
                IF DATABASEPROPERTYEX(@n, 'Status') = 'ONLINE' EXEC('ALTER DATABASE {Quote(target)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE');
                EXEC('DROP DATABASE {Quote(target)}');
            END
            """, c) { CommandTimeout = 600 };
        cmd.Parameters.AddWithValue("@n", target);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExecAsync(SqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = (int)SqlBackupExecutor.CommandTimeout.TotalSeconds };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
}
