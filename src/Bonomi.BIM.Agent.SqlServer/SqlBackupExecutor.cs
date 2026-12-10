using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Bonomi.BIM.Contracts.Agents;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer;

/// <summary>
/// TailLog: BACKUP LOG ... WITH NORECOVERY, o fencing da troca planejada (SDD §16.3).
/// Differential e Monthly (completo COPY_ONLY, fora da cadeia) entram no sprint 9 (SDD §19.2).
/// </summary>
public enum SqlBackupKind { Full, Log, TailLog, Differential, Monthly }

public sealed record LastBackups(DateTimeOffset? Full, DateTimeOffset? Log, DateTimeOffset? Differential = null, DateTimeOffset? Monthly = null);

/// <summary>
/// BACKUP DATABASE/LOG com CHECKSUM, RESTORE VERIFYONLY, metadados do msdb e SHA-256 (SDD §14.3).
/// <paramref name="serverBackupDirectory"/> é o diretório como o SQL Server o vê; <paramref name="localBackupDirectory"/>,
/// como o agente o vê (iguais quando os dois rodam no mesmo sistema de arquivos).
/// Nunca lança por erro do SQL Server: devolve um BackupReport com Succeeded = false.
/// </summary>
public sealed partial class SqlBackupExecutor(string connectionString, string serverBackupDirectory, string? localBackupDirectory = null)
    : IBackupExecutor, Sync.IShippingSource
{
    /// <summary>Caminho do arquivo de backup visto pelo SQL Server.</summary>
    public string ServerPathOf(string database, string fileName)
        => $"{serverBackupDirectory.TrimEnd('/', '\\')}{_serverSeparator}{SafeName(database)}{_serverSeparator}{fileName}";

    public string LocalPathOf(BackupReport report) => LocalPathOf(report.DatabaseName, report.FileName!);
    public string LocalPathOf(string database, string fileName) => Path.Combine(_local, SafeName(database), fileName);

    private readonly string _local = localBackupDirectory ?? serverBackupDirectory;
    private readonly char _serverSeparator = serverBackupDirectory.Contains('\\') ? '\\' : '/';
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromHours(2);

    public async Task<BackupReport> BackupAsync(string database, SqlBackupKind kind, CancellationToken ct, Guid? commandId = null)
    {
        var type = TypeOf(kind);
        var started = DateTimeOffset.UtcNow;
        var instance = "";
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            instance = await ScalarAsync<string>(conn, "SELECT CAST(ISNULL(SERVERPROPERTY('InstanceName'), 'MSSQLSERVER') AS nvarchar(128))", null, ct);

            var canonical = await ScalarAsync<string?>(conn, "SELECT name FROM sys.databases WHERE name = @n AND database_id > 4", ("@n", database), ct);
            if (canonical is null) return BackupReport.Failure(instance, database, type, $"Banco '{database}' não encontrado na instância.", started, commandId);

            var folder = SafeName(canonical);
            var stamp = started.UtcDateTime.ToString("yyyyMMddHHmmssfff");
            var isLog = kind is SqlBackupKind.Log or SqlBackupKind.TailLog;
            var tag = kind switch { SqlBackupKind.Full => "FULL", SqlBackupKind.Differential => "DIFF", SqlBackupKind.Monthly => "MONTHLY", _ => "LOG" };
            var fileName = $"{folder}_{tag}_{stamp}_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.{(isLog ? "trn" : "bak")}";
            var serverDir = $"{serverBackupDirectory.TrimEnd('/', '\\')}{_serverSeparator}{folder}";
            var serverPath = $"{serverDir}{_serverSeparator}{fileName}";

            await BackupFolder.EnsureAsync(async c =>
            {
                try { await ExecAsync(conn, "EXEC master.sys.xp_create_subdir @d", ("@d", serverDir), c); }
                catch (SqlException e) when (BackupFolder.IsPermissionDenied(e.Number, e.Message)) { throw new BackupFolderDeniedException(e.Message); }
            }, Path.Combine(_local, folder), ct);
            var quoted = "[" + canonical.Replace("]", "]]") + "]";
            var backupSql = kind switch
            {
                SqlBackupKind.Full => $"BACKUP DATABASE {quoted} TO DISK = @p WITH CHECKSUM, INIT",
                SqlBackupKind.Differential => $"BACKUP DATABASE {quoted} TO DISK = @p WITH DIFFERENTIAL, CHECKSUM, INIT",
                SqlBackupKind.Monthly => $"BACKUP DATABASE {quoted} TO DISK = @p WITH COPY_ONLY, CHECKSUM, INIT",
                SqlBackupKind.TailLog => $"BACKUP LOG {quoted} TO DISK = @p WITH CHECKSUM, INIT, NORECOVERY",
                _ => $"BACKUP LOG {quoted} TO DISK = @p WITH CHECKSUM, INIT"
            };
            if (kind == SqlBackupKind.TailLog) await TailLogAsync(conn, quoted, backupSql, serverPath, ct);
            else await ExecAsync(conn, backupSql, ("@p", serverPath), ct);
            await ExecAsync(conn, "RESTORE VERIFYONLY FROM DISK = @p WITH CHECKSUM", ("@p", serverPath), ct);

            await using var meta = new SqlCommand("""
                SELECT TOP 1 bs.backup_set_uuid, bs.first_lsn, bs.last_lsn, bs.checkpoint_lsn, bs.database_backup_lsn,
                       bs.last_recovery_fork_guid, bs.first_recovery_fork_guid,
                       DATEADD(minute, DATEDIFF(minute, GETDATE(), GETUTCDATE()), bs.backup_start_date),
                       DATEADD(minute, DATEDIFF(minute, GETDATE(), GETUTCDATE()), bs.backup_finish_date)
                FROM msdb.dbo.backupset bs
                JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id
                WHERE mf.physical_device_name = @p
                ORDER BY bs.backup_set_id DESC
                """, conn);
            meta.Parameters.AddWithValue("@p", serverPath);
            await using var r = await meta.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return BackupReport.Failure(instance, canonical, type, "Backup sem registro no msdb.", started, commandId);

            var localPath = Path.Combine(_local, folder, fileName);
            var info = new FileInfo(localPath);
            if (!info.Exists) return BackupReport.Failure(instance, canonical, type, $"Arquivo não encontrado pelo agente em {localPath}.", started, commandId);
            var sha = await BackupHasher.ComputeSha256Async(localPath, ct);

            return new BackupReport(instance, canonical, type, true, null, fileName, serverPath, info.Length, sha,
                r.GetDecimal(1), r.GetDecimal(2), r.IsDBNull(3) ? 0 : r.GetDecimal(3), r.IsDBNull(4) ? 0 : r.GetDecimal(4),
                r.IsDBNull(5) ? null : r.GetGuid(5), r.IsDBNull(6) ? null : r.GetGuid(6), r.GetGuid(0),
                Utc(r.GetDateTime(7)), Utc(r.GetDateTime(8)), commandId);
        }
        catch (Exception ex) when (ex is SqlException or IOException or UnauthorizedAccessException)
        {
            return BackupReport.Failure(instance, database, type, ex.Message, started, commandId);
        }
    }

    /// <summary>
    /// O tail-log com NORECOVERY precisa de acesso exclusivo: as conexões abertas são derrubadas (SINGLE_USER WITH ROLLBACK
    /// IMMEDIATE, SDD §16.4). Se o backup falhar, o banco volta a MULTI_USER e continua sendo o primário.
    /// </summary>
    private static async Task TailLogAsync(SqlConnection conn, string quoted, string backupSql, string serverPath, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await ExecAsync(conn, $"ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", ("@x", 0), ct);
                await ExecAsync(conn, backupSql, ("@p", serverPath), ct);
                return;
            }
            catch (SqlException) when (attempt < 3)
            {
                await TryMultiUserAsync(conn, quoted, ct);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            catch (SqlException)
            {
                await TryMultiUserAsync(conn, quoted, ct);
                throw;
            }
        }
    }

    private static async Task TryMultiUserAsync(SqlConnection conn, string quoted, CancellationToken ct)
    {
        try { await ExecAsync(conn, $"ALTER DATABASE {quoted} SET MULTI_USER", ("@x", 0), ct); } // falha se já virou RESTORING
        catch (SqlException) { }
    }

    /// <summary>
    /// Último backup de cada tipo registrado no msdb (o agendamento continua certo depois de reiniciar), só da encarnação
    /// atual do banco: depois de restaurado (reconstrução, promoção) o database_guid muda e o primeiro completo é pedido já.
    /// </summary>
    public async Task<LastBackups> GetLastBackupsAsync(string database, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        // Com AUTO_CLOSE (padrão do Express), enquanto o banco fecha logo depois de um backup, sys.database_recovery_status
        // devolve database_guid NULL por alguns milissegundos e a consulta perdia o completo (achado no CI do sprint 15).
        // Banco ONLINE: tenta de novo a cada 200 ms, por até 5 s.
        await using var cmd = new SqlCommand("""
            DECLARE @g uniqueidentifier, @i int = 0;
            WHILE 1 = 1
            BEGIN
                SET @g = (SELECT database_guid FROM sys.database_recovery_status WHERE database_id = DB_ID(@n));
                IF @g IS NOT NULL OR @i >= 25 OR NOT EXISTS (SELECT 1 FROM sys.databases WHERE name = @n AND state = 0) BREAK;
                SET @i += 1;
                WAITFOR DELAY '00:00:00.200';
            END
            SELECT bs.type, bs.is_copy_only, MAX(DATEADD(minute, DATEDIFF(minute, GETDATE(), GETUTCDATE()), bs.backup_finish_date))
            FROM msdb.dbo.backupset bs
            WHERE bs.database_name = @n AND bs.type IN ('D', 'I', 'L') AND bs.database_guid = @g
              AND EXISTS (SELECT 1 FROM msdb.dbo.backupmediafamily mf
                          WHERE mf.media_set_id = bs.media_set_id AND mf.physical_device_name LIKE @dir ESCAPE '|')
            GROUP BY bs.type, bs.is_copy_only
            """, conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@n", database);
        // Só backups da pasta do agente (SDD §30, D56): completo do Acronis ou de um plano de manutenção não é base da cadeia.
        cmd.Parameters.AddWithValue("@dir", OwnFolderPattern(database));
        DateTimeOffset? full = null, log = null, diff = null, monthly = null;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var at = Utc(r.GetDateTime(2));
            switch (r.GetString(0), r.GetBoolean(1))
            {
                case ("D", false): full = at; break;
                case ("D", true): monthly = at; break; // completo COPY_ONLY (mensal, SDD §19.2)
                case ("I", _): diff = at; break;
                case ("L", false): log = at; break;
            }
        }
        return new LastBackups(full, log, diff, monthly);
    }

    /// <summary>Backups deste agente que ainda estão no disco, para a retenção (SDD §19.2).</summary>
    public async Task<IReadOnlyList<BackupFileInfo>> ListLocalBackupsAsync(string database, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("""
            SELECT bs.type, bs.is_copy_only, mf.physical_device_name,
                   DATEADD(minute, DATEDIFF(minute, GETDATE(), GETUTCDATE()), bs.backup_finish_date)
            FROM msdb.dbo.backupset bs
            JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id
            WHERE bs.database_name = @n AND bs.type IN ('D', 'I', 'L') AND mf.physical_device_name LIKE @dir ESCAPE '|'
            """, conn);
        var folder = SafeName(database);
        var prefix = $"{serverBackupDirectory.TrimEnd('/', '\\')}{_serverSeparator}{folder}{_serverSeparator}";
        cmd.Parameters.AddWithValue("@n", database);
        cmd.Parameters.AddWithValue("@dir", prefix.Replace("|", "||").Replace("%", "|%").Replace("_", "|_").Replace("[", "|[") + "%");
        var result = new List<BackupFileInfo>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var serverPath = r.GetString(2);
            if (!File.Exists(Path.Combine(_local, folder, Sync.SqlRestoreExecutor.FileNameOf(serverPath)))) continue;
            var kind = (r.GetString(0), r.GetBoolean(1)) switch
            {
                ("D", false) => SqlBackupKind.Full,
                ("D", true) => SqlBackupKind.Monthly,
                ("I", _) => SqlBackupKind.Differential,
                _ => SqlBackupKind.Log,
            };
            result.Add(new BackupFileInfo(serverPath, kind, Utc(r.GetDateTime(3))));
        }
        return result.DistinctBy(f => f.Path).ToList();
    }

    private string OwnFolderPattern(string database)
    {
        var prefix = $"{serverBackupDirectory.TrimEnd('/', '\\')}{_serverSeparator}{SafeName(database)}{_serverSeparator}";
        return prefix.Replace("|", "||").Replace("%", "|%").Replace("_", "|_").Replace("[", "|[") + "%";
    }

    /// <summary>
    /// Apaga o que o <see cref="RetentionPlanner"/> permite. O SQL Server é o dono dos arquivos (Linux: 640 mssql), então a
    /// exclusão vai por xp_delete_file, que só apaga arquivos de backup válidos. Devolve os caminhos apagados.
    /// </summary>
    public async Task<IReadOnlyList<string>> ApplyRetentionAsync(string database, BackupPolicy policy, DateTimeOffset now, CancellationToken ct)
    {
        var plan = RetentionPlanner.FilesToDelete(await ListLocalBackupsAsync(database, ct), policy, now);
        if (plan.Count == 0) return [];
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        var deleted = new List<string>();
        foreach (var f in plan)
        {
            var local = Path.Combine(_local, SafeName(database), Sync.SqlRestoreExecutor.FileNameOf(f.Path));
            try { await ExecAsync(conn, "EXEC master.dbo.xp_delete_file 0, @p", ("@p", f.Path), ct); }
            catch (SqlException) { /* tenta pelo agente abaixo */ }
            if (File.Exists(local))
                try { File.Delete(local); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            _hashes.Remove(local);
            deleted.Add(f.Path);
        }
        return deleted;
    }

    private readonly Dictionary<string, (long Size, DateTime Modified, string Sha)> _hashes = new();

    /// <summary>
    /// Backups deste agente a enviar aos secundários (SDD §15.4): do penúltimo backup completo em diante, para que um
    /// secundário que perdeu a troca do completo diário ainda receba os logs da cadeia antiga. Lidos do msdb.
    /// </summary>
    public async Task<IReadOnlyList<Sync.ShippableBackup>> ListShippableAsync(string database, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("""
            WITH ours AS (
                SELECT bs.backup_set_id, bs.type, bs.backup_set_uuid, bs.first_lsn, bs.last_lsn, bs.database_backup_lsn,
                       bs.last_recovery_fork_guid, bs.first_recovery_fork_guid, mf.physical_device_name,
                       DATEADD(minute, DATEDIFF(minute, GETDATE(), GETUTCDATE()), bs.backup_start_date) AS started,
                       DATEADD(minute, DATEDIFF(minute, GETDATE(), GETUTCDATE()), bs.backup_finish_date) AS finished
                FROM msdb.dbo.backupset bs
                JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id
                WHERE bs.database_name = @n AND bs.type IN ('D', 'L') AND bs.is_copy_only = 0 AND bs.is_damaged = 0
                  AND mf.physical_device_name LIKE @dir ESCAPE '|'
            ), current_db AS (
                -- Só a encarnação atual do banco: depois de DROP + RESTORE (reconstrução) o database_guid muda (SDD §16.8).
                SELECT TOP 1 bs.database_guid FROM msdb.dbo.backupset bs JOIN ours o ON o.backup_set_id = bs.backup_set_id ORDER BY bs.backup_set_id DESC
            ), mine AS (
                SELECT o.* FROM ours o JOIN msdb.dbo.backupset bs ON bs.backup_set_id = o.backup_set_id
                WHERE bs.database_guid = (SELECT database_guid FROM current_db)
            )
            SELECT backup_set_id, type, backup_set_uuid, first_lsn, last_lsn, database_backup_lsn, last_recovery_fork_guid, physical_device_name, started, finished, first_recovery_fork_guid
            FROM mine
            WHERE backup_set_id >= ISNULL((SELECT MIN(backup_set_id) FROM (SELECT TOP 2 backup_set_id FROM mine WHERE type = 'D' ORDER BY backup_set_id DESC) f), 0)
            ORDER BY backup_set_id
            """, conn);
        var folder = SafeName(database);
        var prefix = $"{serverBackupDirectory.TrimEnd('/', '\\')}{_serverSeparator}{folder}{_serverSeparator}";
        cmd.Parameters.AddWithValue("@n", database);
        cmd.Parameters.AddWithValue("@dir", prefix.Replace("|", "||").Replace("%", "|%").Replace("_", "|_").Replace("[", "|[") + "%");

        var rows = new List<(string Type, Guid Uuid, decimal First, decimal Last, decimal DbLsn, Guid? Fork, string Path, DateTimeOffset Started, DateTimeOffset Finished, Guid? FirstFork)>();
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                rows.Add((r.GetString(1), r.GetGuid(2), r.GetDecimal(3), r.GetDecimal(4), r.IsDBNull(5) ? 0 : r.GetDecimal(5),
                    r.IsDBNull(6) ? null : r.GetGuid(6), r.GetString(7), Utc(r.GetDateTime(8)), Utc(r.GetDateTime(9)), r.IsDBNull(10) ? null : r.GetGuid(10)));

        var result = new List<Sync.ShippableBackup>();
        foreach (var row in rows)
        {
            var fileName = Sync.SqlRestoreExecutor.FileNameOf(row.Path);
            var local = Path.Combine(_local, folder, fileName);
            var info = new FileInfo(local);
            if (!info.Exists) continue;
            if (!_hashes.TryGetValue(local, out var h) || h.Size != info.Length || h.Modified != info.LastWriteTimeUtc)
                _hashes[local] = h = (info.Length, info.LastWriteTimeUtc, await BackupHasher.ComputeSha256Async(local, ct));
            result.Add(new Sync.ShippableBackup(new Sync.BackupManifest(1, database, row.Type == "D" ? "Full" : "TransactionLog", fileName, info.Length, h.Sha,
                row.Uuid, row.First, row.Last, row.DbLsn, row.Fork ?? Guid.Empty, row.Started, row.Finished, row.FirstFork), local));
        }
        return result;
    }

    private static string TypeOf(SqlBackupKind kind) => kind switch
    {
        SqlBackupKind.Full => "Full",
        SqlBackupKind.Differential => "Differential",
        SqlBackupKind.Monthly => "Monthly",
        _ => "TransactionLog",
    };

    private static DateTimeOffset Utc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    public static string SafeName(string name) => UnsafeChars().Replace(name, "_");

    private static async Task ExecAsync(SqlConnection c, string sql, (string, object) p, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = (int)CommandTimeout.TotalSeconds };
        cmd.Parameters.AddWithValue(p.Item1, p.Item2);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<T> ScalarAsync<T>(SqlConnection c, string sql, (string, object)? p, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, c);
        if (p is { } x) cmd.Parameters.AddWithValue(x.Item1, x.Item2);
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is null or DBNull ? default! : (T)v;
    }

    [GeneratedRegex("[^A-Za-z0-9_-]")]
    private static partial Regex UnsafeChars();
}

public static class BackupHasher
{
    public static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct));
    }
}

/// <summary>Cópia verificada para um diretório montado (SDD §14.4): temporário → hash → renomeia.</summary>
public sealed class BackupTransfer(string targetDirectory)
{
    public async Task<string?> TransferAsync(string localPath, string databaseFolder, string expectedSha256, CancellationToken ct)
    {
        var dir = Path.Combine(targetDirectory, SqlBackupExecutor.SafeName(databaseFolder));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, Path.GetFileName(localPath));
        var partial = final + ".partial";
        try
        {
            await using (var src = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
            await using (var dst = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                await src.CopyToAsync(dst, ct);

            var actual = await BackupHasher.ComputeSha256Async(partial, ct);
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(partial);
                return "SHA-256 divergente no destino; cópia descartada.";
            }
            File.Move(partial, final, overwrite: false);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (File.Exists(partial)) File.Delete(partial);
            return $"Falha na transferência: {ex.Message}";
        }
    }
}
