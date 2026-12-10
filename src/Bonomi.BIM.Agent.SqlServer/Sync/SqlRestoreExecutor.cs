using System.Text;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer.Sync;

public sealed record RestoredPosition(decimal LastLsn, Guid? RecoveryForkId, DateTimeOffset BackupFinishedAt, Guid BackupSetUuid);

public sealed record BackupHeader(string DatabaseName, int BackupType, decimal FirstLsn, decimal LastLsn, Guid BackupSetGuid);

public sealed record RestoreHistoryEntry(bool IsFull, string FileName, Guid BackupSetUuid, decimal FirstLsn, decimal LastLsn, DateTimeOffset RestoredAt);

/// <summary>Operações de restauração no secundário. O estado vem do próprio SQL Server (msdb), nunca da memória (CT012).</summary>
public interface IRestoreExecutor
{
    /// <summary>state_desc do banco, ou null se não existe.</summary>
    Task<string?> GetDatabaseStateAsync(string database, CancellationToken ct);
    Task<RestoredPosition?> GetRestoredPositionAsync(string database, CancellationToken ct);
    Task<BackupHeader> ReadHeaderAsync(string serverPath, CancellationToken ct);
    /// <param name="replace">Só para recomeçar uma réplica em RESTORING por um completo mais novo (quem chama confere o estado).</param>
    Task RestoreFullAsync(string database, string serverPath, CancellationToken ct, bool replace = false);
    Task RestoreLogAsync(string database, string serverPath, CancellationToken ct);
    Task<IReadOnlyList<RestoreHistoryEntry>> ListRecentRestoresAsync(string database, int take, CancellationToken ct);
}

public sealed class SqlRestoreExecutor(string connectionString) : IRestoreExecutor
{
    private const string LocalToUtc = "DATEADD(minute, DATEDIFF(minute, GETDATE(), GETUTCDATE()), {0})";

    public async Task<string?> GetDatabaseStateAsync(string database, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT state_desc FROM sys.databases WHERE name = @n", c);
        cmd.Parameters.AddWithValue("@n", database);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    /// <summary>
    /// Posição atual: redo_start_lsn do banco em RESTORING (vale também para quem virou RESTORING por tail-log, sem
    /// histórico de restauração, SDD §16.8); horário e fork vêm do backupset com esse last_lsn. Sem isso, o último restore.
    /// </summary>
    public async Task<RestoredPosition?> GetRestoredPositionAsync(string database, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand($"""
            DECLARE @redo numeric(25,0) = (SELECT TOP 1 mf.redo_start_lsn FROM sys.master_files mf
                JOIN sys.databases d ON d.database_id = mf.database_id WHERE d.name = @n AND d.state_desc = 'RESTORING' AND mf.type = 0 ORDER BY mf.file_id);
            IF @redo IS NOT NULL AND EXISTS (SELECT 1 FROM msdb.dbo.backupset WHERE database_name = @n AND last_lsn = @redo)
                SELECT TOP 1 bs.last_lsn, bs.last_recovery_fork_guid, {string.Format(LocalToUtc, "bs.backup_finish_date")}, bs.backup_set_uuid
                FROM msdb.dbo.backupset bs WHERE bs.database_name = @n AND bs.last_lsn = @redo ORDER BY bs.backup_set_id DESC;
            ELSE
                SELECT TOP 1 bs.last_lsn, bs.last_recovery_fork_guid, {string.Format(LocalToUtc, "bs.backup_finish_date")}, bs.backup_set_uuid
                FROM msdb.dbo.restorehistory rh JOIN msdb.dbo.backupset bs ON bs.backup_set_id = rh.backup_set_id
                WHERE rh.destination_database_name = @n
                ORDER BY rh.restore_history_id DESC;
            """, c);
        cmd.Parameters.AddWithValue("@n", database);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new RestoredPosition(r.GetDecimal(0), r.IsDBNull(1) ? null : r.GetGuid(1), Utc(r.GetDateTime(2)), r.GetGuid(3));
    }

    public async Task<BackupHeader> ReadHeaderAsync(string serverPath, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("RESTORE HEADERONLY FROM DISK = @p", c) { CommandTimeout = 600 };
        cmd.Parameters.AddWithValue("@p", serverPath);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InvalidOperationException("Arquivo sem conjunto de backup.");
        return new BackupHeader(r.GetString(r.GetOrdinal("DatabaseName")), Convert.ToInt32(r["BackupType"]),
            r.GetDecimal(r.GetOrdinal("FirstLSN")), r.GetDecimal(r.GetOrdinal("LastLSN")), r.GetGuid(r.GetOrdinal("BackupSetGUID")));
    }

    /// <summary>
    /// RESTORE DATABASE ... WITH NORECOVERY, CHECKSUM, MOVE para os diretórios padrão da instância. Os nomes lógicos
    /// vêm de RESTORE FILELISTONLY (seção 7.3).
    /// </summary>
    public async Task RestoreFullAsync(string database, string serverPath, CancellationToken ct, bool replace = false)
    {
        await using var c = await OpenAsync(ct);
        string dataDir, logDir;
        await using (var paths = new SqlCommand("SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(400)), CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(400))", c))
        await using (var r = await paths.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            (dataDir, logDir) = (r.GetString(0), r.GetString(1));
        }

        var files = new List<(string Logical, string Type, string Physical)>();
        await using (var list = new SqlCommand("RESTORE FILELISTONLY FROM DISK = @p", c) { CommandTimeout = 600 })
        {
            list.Parameters.AddWithValue("@p", serverPath);
            await using var r = await list.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                files.Add((r.GetString(r.GetOrdinal("LogicalName")), r.GetString(r.GetOrdinal("Type")), r.GetString(r.GetOrdinal("PhysicalName"))));
        }

        var safe = SqlBackupExecutor.SafeName(database);
        var sql = new StringBuilder($"RESTORE DATABASE {Quote(database)} FROM DISK = @p WITH NORECOVERY, CHECKSUM{(replace ? ", REPLACE" : "")}");
        await using var restore = new SqlCommand { Connection = c, CommandTimeout = (int)SqlBackupExecutor.CommandTimeout.TotalSeconds };
        restore.Parameters.AddWithValue("@p", serverPath);
        for (var i = 0; i < files.Count; i++)
        {
            var (logical, type, physical) = files[i];
            var dir = type == "L" ? logDir : dataDir;
            var ext = type == "L" ? ".ldf" : i == 0 ? ".mdf" : Path.GetExtension(physical.Replace('\\', '/')) is { Length: > 0 } e ? e : ".ndf";
            sql.Append($", MOVE @l{i} TO @f{i}");
            restore.Parameters.AddWithValue($"@l{i}", logical);
            restore.Parameters.AddWithValue($"@f{i}", $"{dir}{safe}_{SqlBackupExecutor.SafeName(logical)}{ext}");
        }
        restore.CommandText = sql.ToString();
        await restore.ExecuteNonQueryAsync(ct);
    }

    /// <param name="stopAtServerLocal">STOPAT no relógio do SQL Server (RF074); nulo aplica o log inteiro.</param>
    public Task RestoreLogAsync(string database, string serverPath, CancellationToken ct) => RestoreLogAsync(database, serverPath, null, ct);

    public async Task RestoreLogAsync(string database, string serverPath, DateTime? stopAtServerLocal, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand($"RESTORE LOG {Quote(database)} FROM DISK = @p WITH NORECOVERY, CHECKSUM{(stopAtServerLocal is null ? "" : ", STOPAT = @t")}", c)
        { CommandTimeout = (int)SqlBackupExecutor.CommandTimeout.TotalSeconds };
        cmd.Parameters.AddWithValue("@p", serverPath);
        if (stopAtServerLocal is { } t) cmd.Parameters.Add(new SqlParameter("@t", System.Data.SqlDbType.DateTime2) { Value = t });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Diferencial sobre um completo restaurado com NORECOVERY (os arquivos já foram movidos pelo completo).</summary>
    public async Task RestoreDifferentialAsync(string database, string serverPath, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand($"RESTORE DATABASE {Quote(database)} FROM DISK = @p WITH NORECOVERY, CHECKSUM", c)
        { CommandTimeout = (int)SqlBackupExecutor.CommandTimeout.TotalSeconds };
        cmd.Parameters.AddWithValue("@p", serverPath);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<RestoreHistoryEntry>> ListRecentRestoresAsync(string database, int take, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand($"""
            SELECT TOP (@take) rh.restore_type, mf.physical_device_name, bs.backup_set_uuid, bs.first_lsn, bs.last_lsn, {string.Format(LocalToUtc, "rh.restore_date")}
            FROM msdb.dbo.restorehistory rh
            JOIN msdb.dbo.backupset bs ON bs.backup_set_id = rh.backup_set_id
            JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id
            WHERE rh.destination_database_name = @n AND rh.restore_type IN ('D', 'L')
            ORDER BY rh.restore_history_id DESC
            """, c);
        cmd.Parameters.AddWithValue("@take", take);
        cmd.Parameters.AddWithValue("@n", database);
        var list = new List<RestoreHistoryEntry>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new RestoreHistoryEntry(r.GetString(0) == "D", FileNameOf(r.GetString(1)), r.GetGuid(2), r.GetDecimal(3), r.GetDecimal(4), Utc(r.GetDateTime(5))));
        return list;
    }

    internal static string FileNameOf(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    private static DateTimeOffset Utc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }
}
