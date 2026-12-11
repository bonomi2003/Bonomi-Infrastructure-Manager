using Bonomi.BIM.Contracts.Sync;
using Bonomi.BIM.Domain.Replication;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer.Sync;

public sealed record ReplicaRun(ReplicaStatusReport Status, IReadOnlyList<SyncOperationReport> Operations);

public interface IReplicaRestorer
{
    Task<ReplicaRun> RunAsync(string sourceDatabase, string targetDatabase, bool paused, CancellationToken ct);
    /// <summary>Reconstrução (SDD §16.8): descarta os backups recebidos antes, de outra linhagem do banco.</summary>
    Task ClearInboxAsync(string sourceDatabase, CancellationToken ct);
}

/// <summary>
/// Restauração contínua no secundário (SDD §15.4): confere hash e cabeçalho, inicializa com NORECOVERY,
/// aplica os logs na ordem do <see cref="RestorePlanner"/> e nunca restaura por cima de banco ONLINE.
/// Com a cadeia quebrada, recomeça pelo completo mais novo que chegar (SDD §18.9).
/// </summary>
public sealed class RestoreWorker(IRestoreExecutor sql, string localInbox, string serverInbox) : IReplicaRestorer
{
    public const string RejectedFolder = "rejected";
    public const int HistoryInReport = 30;
    private readonly char _serverSeparator = serverInbox.Contains('\\') ? '\\' : '/';
    private readonly Dictionary<string, (long Size, DateTime Modified)> _verified = new();

    // O laço de sincronização e o comando RestoreLog do failover dividem este worker: um RESTORE por vez,
    // senão a outra execução lê a posição no meio de um RESTORE (redo_start_lsn ausente) e conclui "sem restauração".
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<ReplicaRun> RunAsync(string sourceDatabase, string targetDatabase, bool paused, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await RunExclusiveAsync(sourceDatabase, targetDatabase, paused, ct); }
        finally { _gate.Release(); }
    }

    public async Task ClearInboxAsync(string sourceDatabase, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var dir = Path.Combine(localInbox, SqlBackupExecutor.SafeName(sourceDatabase));
            if (!Directory.Exists(dir)) return;
            // Manifesto primeiro: arquivo sem manifesto é tratado como "ainda chegando" e nunca é restaurado.
            foreach (var f in Directory.GetFiles(dir, "*" + BackupManifest.Extension).Concat(Directory.GetFiles(dir)))
                if (File.Exists(f)) File.Delete(f);
            _verified.Clear();
        }
        finally { _gate.Release(); }
    }

    private async Task<ReplicaRun> RunExclusiveAsync(string sourceDatabase, string targetDatabase, bool paused, CancellationToken ct)
    {
        var folder = SqlBackupExecutor.SafeName(sourceDatabase);
        var ops = new List<SyncOperationReport>();
        var manifests = await ReadVerifiedAsync(sourceDatabase, folder, ops, ct);
        string? lastError = null;
        string? block = null;

        var state = await sql.GetDatabaseStateAsync(targetDatabase, ct);
        if (state is null)
        {
            var full = manifests.Where(m => m.IsFull).MaxBy(m => m.LastLsn);
            if (full is null) block = ReplicaBlockReasons.NoFullBackup;
            else if (!paused)
            {
                lastError = await TryAsync(async () =>
                {
                    await CheckHeaderAsync(full, folder, ct);
                    await sql.RestoreFullAsync(targetDatabase, ServerPath(folder, full.FileName), ct);
                });
                state = await sql.GetDatabaseStateAsync(targetDatabase, ct);
            }
        }
        else if (!string.Equals(state, "RESTORING", StringComparison.OrdinalIgnoreCase))
        {
            block = ReplicaBlockReasons.DatabaseOnline; // RF097
        }

        var position = state is null || block is not null ? null : await sql.GetRestoredPositionAsync(targetDatabase, ct);
        var pending = position is null ? manifests.Count : 0;
        // Segunda volta só quando a cadeia quebrou e há um completo mais novo na pasta: a réplica recomeça por ele.
        for (var pass = 0; position is not null && pass < 2; pass++)
        {
            var logs = manifests.Where(m => !m.IsFull).Select(ToMetadata).ToList();
            var baseFull = new BackupFileMetadata(Guid.Empty, BackupType.Full, "", position.LastLsn, position.LastLsn,
                position.RecoveryForkId ?? Guid.Empty, position.BackupFinishedAt, ChecksumVerified: true);
            var plan = RestorePlanner.Plan(baseFull, position.LastLsn, logs);
            var current = position.LastLsn;
            if (!paused)
            {
                foreach (var next in plan.FilesToRestore)
                {
                    var m = manifests.First(x => x.FileName == next.FileName);
                    lastError = await TryAsync(async () =>
                    {
                        await CheckHeaderAsync(m, folder, ct);
                        await sql.RestoreLogAsync(targetDatabase, ServerPath(folder, m.FileName), ct);
                    });
                    if (lastError is not null) break;
                    current = m.LastLsn;
                }
            }
            if (plan.BreakReason is { } reason && lastError is null && (paused || current == plan.ExpectedNextFirstLsn))
                block = reason == ChainBreakReason.MissingLog ? ReplicaBlockReasons.MissingLog : ReplicaBlockReasons.RecoveryForkMismatch;
            pending = logs.Count(l => l.LastLsn > current);
            position = await sql.GetRestoredPositionAsync(targetDatabase, ct);

            if (block is null || paused || lastError is not null) break;
            if (manifests.Where(m => m.IsFull && m.LastLsn > current).MaxBy(m => m.LastLsn) is not { } newer) break;
            // O banco está em RESTORING (conferido acima, RF097): ele só tem o que veio do primário, recomeçar não perde nada.
            lastError = await TryAsync(async () =>
            {
                await CheckHeaderAsync(newer, folder, ct);
                await sql.RestoreFullAsync(targetDatabase, ServerPath(folder, newer.FileName), ct, replace: true);
            });
            if (lastError is not null) break;
            block = null;
            position = await sql.GetRestoredPositionAsync(targetDatabase, ct);
        }

        if (!paused && block is null && lastError is null && position is not null)
            PruneApplied(folder, manifests, position.LastLsn);

        if (state is not null && block is not ReplicaBlockReasons.DatabaseOnline)
            ops.AddRange((await sql.ListRecentRestoresAsync(targetDatabase, HistoryInReport, ct)).Select(h => new SyncOperationReport(
                sourceDatabase, h.IsFull ? "Initialize" : "Restore", h.FileName, h.BackupSetUuid, h.FirstLsn, h.LastLsn, true, null, h.RestoredAt)));

        return new ReplicaRun(new ReplicaStatusReport(sourceDatabase, state ?? "", position?.LastLsn, position?.BackupFinishedAt,
            pending, block, lastError), ops);
    }

    /// <summary>
    /// SDD §34 (D69): com a réplica saudável, apaga os arquivos já restaurados (LSN final até a posição atual) e deixa
    /// no lugar do manifesto um marcador, para o primário não reenviar. Marcadores anteriores ao penúltimo completo
    /// saem também: o primário só confere a partir dele (ListShippableAsync). Melhor esforço: falha fica para a próxima.
    /// </summary>
    private void PruneApplied(string folder, List<BackupManifest> manifests, decimal restoredLsn)
    {
        var dir = Path.Combine(localInbox, folder);
        foreach (var m in manifests.Where(m => m.LastLsn <= restoredLsn))
        {
            var data = Path.Combine(dir, m.FileName);
            try
            {
                File.Move(data + BackupManifest.Extension, data + BackupManifest.AppliedExtension, overwrite: true);
                File.Delete(data);
                _verified.Remove(data);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var markers = Directory.EnumerateFiles(dir, "*" + BackupManifest.AppliedExtension)
            .Select(path => (path, m: BackupManifest.TryReadAsync(path, CancellationToken.None, BackupManifest.AppliedExtension).GetAwaiter().GetResult()))
            .Where(x => x.m is not null).ToList();
        var fulls = markers.Select(x => x.m!).Concat(manifests).Where(m => m.IsFull)
            .Select(m => m.FinishedAt).Distinct().OrderDescending().ToList();
        if (fulls.Count < 2) return;
        foreach (var (path, m) in markers.Where(x => x.m!.FinishedAt < fulls[1]))
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static BackupFileMetadata ToMetadata(BackupManifest m)
        => new(m.BackupSetUuid, BackupType.TransactionLog, m.FileName, m.FirstLsn, m.LastLsn, m.RecoveryForkId, m.FinishedAt, ChecksumVerified: true)
        { FirstRecoveryForkId = m.FirstRecoveryForkId };

    private string ServerPath(string folder, string file) => $"{serverInbox.TrimEnd('/', '\\')}{_serverSeparator}{folder}{_serverSeparator}{file}";

    /// <summary>O cabeçalho gravado pelo SQL Server precisa bater com o manifesto (a cadeia não depende do nome do arquivo).</summary>
    private async Task CheckHeaderAsync(BackupManifest m, string folder, CancellationToken ct)
    {
        var h = await sql.ReadHeaderAsync(ServerPath(folder, m.FileName), ct);
        if (h.FirstLsn != m.FirstLsn || h.LastLsn != m.LastLsn || h.BackupSetGuid != m.BackupSetUuid
            || !string.Equals(h.DatabaseName, m.DatabaseName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Cabeçalho de {m.FileName} não corresponde ao manifesto.");
    }

    private static async Task<string?> TryAsync(Func<Task> action)
    {
        try { await action(); return null; }
        catch (Exception ex) when (ex is SqlException or IOException or InvalidDataException or InvalidOperationException) { return ex.Message; }
    }

    /// <summary>Manifestos com o arquivo presente e SHA-256 conferido. Divergência → rejected/ (CT008, RF091).</summary>
    private async Task<List<BackupManifest>> ReadVerifiedAsync(string database, string folder, List<SyncOperationReport> ops, CancellationToken ct)
    {
        var dir = Path.Combine(localInbox, folder);
        var result = new List<BackupManifest>();
        if (!Directory.Exists(dir)) return result;
        foreach (var manifestPath in Directory.EnumerateFiles(dir, "*" + BackupManifest.Extension).Order())
        {
            var m = await BackupManifest.TryReadAsync(manifestPath, ct);
            var data = manifestPath[..^BackupManifest.Extension.Length];
            if (m is null || !File.Exists(data)) continue;
            if (!string.Equals(m.DatabaseName, database, StringComparison.OrdinalIgnoreCase)) continue;

            var info = new FileInfo(data);
            if (_verified.TryGetValue(data, out var seen) && seen == (info.Length, info.LastWriteTimeUtc)) { result.Add(m); continue; }

            var problem = info.Length != m.SizeBytes ? "tamanho divergente"
                : !string.Equals(await BackupHasher.ComputeSha256Async(data, ct), m.Sha256, StringComparison.OrdinalIgnoreCase) ? "SHA-256 divergente"
                : null;
            if (problem is null)
            {
                _verified[data] = (info.Length, info.LastWriteTimeUtc);
                result.Add(m);
                continue;
            }

            var rejected = Path.Combine(dir, RejectedFolder);
            Directory.CreateDirectory(rejected);
            File.Move(data, Path.Combine(rejected, m.FileName), overwrite: true);
            File.Move(manifestPath, Path.Combine(rejected, m.FileName + BackupManifest.Extension), overwrite: true);
            ops.Add(new SyncOperationReport(database, "Rejected", m.FileName, null, m.FirstLsn, m.LastLsn, false,
                $"{problem}; arquivo isolado em {RejectedFolder}/ e reenvio aguardado.", DateTimeOffset.UtcNow));
        }
        return result;
    }
}
