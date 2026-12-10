using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer.Sync;

/// <summary>Arquivo do plano, na ordem de restauração. Tipo: Full, Monthly, Differential ou TransactionLog.</summary>
public sealed record PointInTimeFile(string FileName, string Type);

/// <summary>Plano calculado pelo BIM (SDD §20.2). <see cref="StopAtUtc"/> vai no último log; nulo restaura tudo.</summary>
public sealed record PointInTimeRequest(string Database, string TargetDatabase, DateTimeOffset? StopAtUtc, IReadOnlyList<PointInTimeFile> Files);

public sealed record PointInTimeReport(
    bool Succeeded, string? Error, string TargetDatabase, int FilesRestored, DateTimeOffset? StopAtUtc, string? CheckDb, long? Rows, int DurationMs);

/// <summary>
/// Restauração a ponto no tempo em um banco novo no mesmo servidor (RF074, SDD §20.3). Nunca sobrescreve um banco
/// existente; em caso de erro apaga o banco parcial que criou.
/// </summary>
public sealed partial class PointInTimeRestorer(string connectionString, SqlBackupExecutor backups)
{
    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,128}$")]
    private static partial Regex SafeDatabaseName();

    [GeneratedRegex(@"^[A-Za-z0-9_\-.]{1,260}$")]
    private static partial Regex SafeFileName();

    public static string? Validate(PointInTimeRequest r)
    {
        if (!SafeDatabaseName().IsMatch(r.TargetDatabase ?? ""))
            return "Nome do banco novo inválido: use letras, números, _ ou - (até 128).";
        if (string.Equals(r.Database, r.TargetDatabase, StringComparison.OrdinalIgnoreCase))
            return "O banco novo não pode ter o mesmo nome do banco de origem.";
        if (r.Files.Count == 0 || r.Files[0].Type is not ("Full" or "Monthly")) return "O plano precisa começar por um backup completo.";
        foreach (var f in r.Files)
        {
            if (!SafeFileName().IsMatch(f.FileName ?? "") || f.FileName!.Contains(".."))
                return $"Nome de arquivo inválido (caminho não é aceito): {f.FileName}";
            if (f.Type is not ("Full" or "Monthly" or "Differential" or "TransactionLog")) return $"Tipo de backup inválido: {f.Type}";
        }
        if (r.Files.Skip(1).Any(f => f.Type is "Full" or "Monthly")) return "O plano tem mais de um backup completo.";
        return null;
    }

    public async Task<PointInTimeReport> RunAsync(PointInTimeRequest r, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        PointInTimeReport Fail(string error, int restored = 0)
            => new(false, error, r.TargetDatabase, restored, r.StopAtUtc, null, null, (int)sw.ElapsedMilliseconds);

        if (Validate(r) is { } invalid) return Fail(invalid);
        var missing = r.Files.FirstOrDefault(f => !File.Exists(backups.LocalPathOf(r.Database, f.FileName)));
        if (missing is not null) return Fail($"Arquivo {missing.FileName} não encontrado na pasta de backup (apagado pela retenção?).");

        var created = false;
        var restored = 0;
        try
        {
            await using var c = new SqlConnection(connectionString);
            await c.OpenAsync(ct);
            if (await ScalarAsync<int>(c, "SELECT COUNT(*) FROM sys.databases WHERE name = @n", ct, ("@n", r.TargetDatabase)) > 0)
                return Fail($"O banco {r.TargetDatabase} já existe neste servidor: escolha outro nome.");
            var needed = await ScalarAsync<long?>(c, "SELECT SUM(CAST(size AS bigint)) * 8192 FROM sys.master_files WHERE database_id = DB_ID(@n)", ct, ("@n", r.Database));
            var free = await ScalarAsync<long?>(c, "SELECT TOP 1 available_bytes FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id, f.file_id) WHERE f.database_id = DB_ID(@n) AND f.type = 0", ct, ("@n", r.Database));
            if (needed is { } n && free is { } fr && fr < n)
                return Fail($"Espaço insuficiente: o banco precisa de {n / 1048576} MB e há {fr / 1048576} MB livres.");
            // STOPAT usa o relógio do SQL Server.
            var offsetMinutes = await ScalarAsync<int>(c, "SELECT DATEDIFF(MINUTE, SYSUTCDATETIME(), SYSDATETIME())", ct);
            DateTime? stopAt = r.StopAtUtc is { } s ? s.UtcDateTime.AddMinutes(offsetMinutes) : null;

            var restorer = new SqlRestoreExecutor(connectionString);
            created = true;
            for (var i = 0; i < r.Files.Count; i++)
            {
                var f = r.Files[i];
                var path = backups.ServerPathOf(r.Database, f.FileName);
                switch (f.Type)
                {
                    case "Full" or "Monthly": await restorer.RestoreFullAsync(r.TargetDatabase, path, ct); break;
                    case "Differential": await restorer.RestoreDifferentialAsync(r.TargetDatabase, path, ct); break;
                    default: await restorer.RestoreLogAsync(r.TargetDatabase, path, i == r.Files.Count - 1 ? stopAt : null, ct); break;
                }
                restored++;
            }

            var q = Quote(r.TargetDatabase);
            await ExecAsync(c, $"RESTORE DATABASE {q} WITH RECOVERY", ct);
            string checkDb;
            try
            {
                await ExecAsync(c, $"DBCC CHECKDB({q}) WITH NO_INFOMSGS, ALL_ERRORMSGS", ct);
                checkDb = "OK";
            }
            catch (SqlException ex) { checkDb = ex.Message; }
            var rows = await ScalarAsync<long>(c, $"""
                SELECT ISNULL(SUM(p.rows), 0) FROM {q}.sys.partitions p JOIN {q}.sys.objects o ON o.object_id = p.object_id
                WHERE o.is_ms_shipped = 0 AND o.type = 'U' AND p.index_id IN (0, 1)
                """, ct);
            var ok = checkDb == "OK";
            // CHECKDB com erro: o banco fica para análise do DBA, marcado como falha.
            return new(ok, ok ? null : $"DBCC CHECKDB: {checkDb}", r.TargetDatabase, restored, r.StopAtUtc, checkDb, rows, (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is SqlException or IOException or InvalidOperationException)
        {
            if (created)
                try { await DropAsync(r.TargetDatabase); } catch (SqlException) { /* o DBA apaga pela tela do SQL */ }
            return Fail(ex.Message, restored);
        }
    }

    private async Task DropAsync(string target)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync();
        await using var cmd = new SqlCommand($"""
            IF DB_ID(@n) IS NOT NULL
            BEGIN
                IF DATABASEPROPERTYEX(@n, 'Status') = 'ONLINE' EXEC('ALTER DATABASE {Quote(target)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE');
                EXEC('DROP DATABASE {Quote(target)}');
            END
            """, c) { CommandTimeout = 600 };
        cmd.Parameters.AddWithValue("@n", target);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(SqlConnection c, string sql, CancellationToken ct, params (string Name, object Value)[] ps)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 600 };
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        var v2 = await cmd.ExecuteScalarAsync(ct);
        if (v2 is null or DBNull) return default!;
        var t = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(v2, t);
    }

    private static async Task ExecAsync(SqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = (int)SqlBackupExecutor.CommandTimeout.TotalSeconds };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
}
