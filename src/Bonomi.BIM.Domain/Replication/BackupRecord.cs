using System.Text.RegularExpressions;

namespace Bonomi.BIM.Domain.Replication;

public enum BackupRecordStatus { Verified, Failed, TransferFailed }

/// <summary>Metadados de um backup concluído, lidos do msdb.dbo.backupset pelo agente.</summary>
public sealed record BackupDetails(
    string FileName, string FilePath, long SizeBytes, string Sha256,
    decimal FirstLsn, decimal LastLsn, decimal CheckpointLsn, decimal DatabaseBackupLsn,
    Guid RecoveryForkId, Guid FirstRecoveryForkId, Guid BackupSetUuid,
    DateTimeOffset StartedAt, DateTimeOffset FinishedAt);

/// <summary>Entidade BackupFile da especificação (seção 13.4). Imutável depois de registrada, exceto a falha de transferência.</summary>
public sealed partial class BackupRecord
{
    private BackupRecord() { }

    public Guid Id { get; private set; }
    public Guid DatabaseId { get; private set; }
    public Guid ServerId { get; private set; }
    public Guid? CommandId { get; private set; }
    public BackupType BackupType { get; private set; }
    public BackupRecordStatus Status { get; private set; }
    public Guid? BackupSetUuid { get; private set; }
    public string FileName { get; private set; } = "";
    public string FilePath { get; private set; } = "";
    public long SizeBytes { get; private set; }
    public string Sha256 { get; private set; } = "";
    public decimal FirstLsn { get; private set; }
    public decimal LastLsn { get; private set; }
    public decimal CheckpointLsn { get; private set; }
    public decimal DatabaseBackupLsn { get; private set; }
    public Guid? RecoveryForkId { get; private set; }
    public Guid? FirstRecoveryForkId { get; private set; }
    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset FinishedAt { get; private set; }
    public DateTimeOffset RecordedAt { get; private set; }
    public string? ErrorMessage { get; private set; }

    public TimeSpan Duration => FinishedAt - StartedAt;

    public static BackupRecord Succeeded(Guid databaseId, Guid serverId, BackupType type, BackupDetails d, Guid? commandId, DateTimeOffset now)
    {
        if (d.LastLsn < d.FirstLsn || d.FirstLsn < 0) throw new DomainException("LSNs do backup inconsistentes.");
        if (!Sha256Hex().IsMatch(d.Sha256 ?? "")) throw new DomainException("SHA-256 do backup inválido.");
        if (d.SizeBytes <= 0) throw new DomainException("Backup sem conteúdo.");
        if (d.FinishedAt < d.StartedAt) throw new DomainException("Horários do backup inconsistentes.");
        if (string.IsNullOrWhiteSpace(d.FileName)) throw new DomainException("Nome do arquivo de backup é obrigatório.");

        return new BackupRecord
        {
            Id = Guid.CreateVersion7(now), DatabaseId = databaseId, ServerId = serverId, CommandId = commandId, BackupType = type,
            Status = BackupRecordStatus.Verified, BackupSetUuid = d.BackupSetUuid, FileName = Clip(d.FileName, 260), FilePath = Clip(d.FilePath, 1000),
            SizeBytes = d.SizeBytes, Sha256 = d.Sha256!.ToLowerInvariant(), FirstLsn = d.FirstLsn, LastLsn = d.LastLsn,
            CheckpointLsn = d.CheckpointLsn, DatabaseBackupLsn = d.DatabaseBackupLsn, RecoveryForkId = d.RecoveryForkId,
            FirstRecoveryForkId = d.FirstRecoveryForkId, StartedAt = d.StartedAt, FinishedAt = d.FinishedAt, RecordedAt = now
        };
    }

    public static BackupRecord Failed(Guid databaseId, Guid serverId, BackupType type, string error, Guid? commandId, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now), DatabaseId = databaseId, ServerId = serverId, CommandId = commandId, BackupType = type,
        Status = BackupRecordStatus.Failed, ErrorMessage = Clip(string.IsNullOrWhiteSpace(error) ? "Falha sem detalhes." : error, 1000),
        StartedAt = now, FinishedAt = now, RecordedAt = now
    };

    public void MarkTransferFailed(string error)
    {
        if (Status != BackupRecordStatus.Verified) throw new DomainException("Só um backup verificado pode falhar na transferência.");
        Status = BackupRecordStatus.TransferFailed;
        ErrorMessage = Clip(error, 1000);
    }

    /// <summary>Entrada do RestorePlanner (sprint 5).</summary>
    public BackupFileMetadata ToMetadata()
        => new(Id, BackupType, FileName, FirstLsn, LastLsn, RecoveryForkId ?? Guid.Empty, FinishedAt, Status == BackupRecordStatus.Verified);

    private static string Clip(string v, int max) => v.Length <= max ? v : v[..max];

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Hex();
}

public enum BackupChainState { NoFullBackup, Healthy, Broken, ForkMismatch }

public sealed record BackupChainStatus(
    BackupChainState State, DateTimeOffset? RecoveryPoint, decimal? BrokenAfterLsn, int LogsSinceFull,
    DateTimeOffset? LastFullAt, DateTimeOffset? LastLogAt);

/// <summary>Detecta falhas na cadeia de backups de um banco (RF076, SDD §14.5).</summary>
public static class BackupChainAnalyzer
{
    public static BackupChainStatus Analyze(IEnumerable<BackupRecord> backups)
    {
        var verified = backups.Where(b => b.Status == BackupRecordStatus.Verified).ToList();
        var lastLogAt = verified.Where(b => b.BackupType == BackupType.TransactionLog).Select(b => (DateTimeOffset?)b.FinishedAt).Max();
        var full = verified.Where(b => b.BackupType == BackupType.Full).OrderByDescending(b => b.FinishedAt).FirstOrDefault();
        if (full is null) return new(BackupChainState.NoFullBackup, null, null, 0, null, lastLogAt);

        // Só logs depois do completo: os de um banco recriado (outra encarnação, LSNs que se sobrepõem) ficam de fora.
        var logs = verified
            .Where(b => b.BackupType == BackupType.TransactionLog && b.LastLsn > full.LastLsn && b.FinishedAt >= full.FinishedAt)
            .DistinctBy(b => (b.FirstLsn, b.LastLsn, b.RecoveryForkId))
            .OrderBy(b => b.FirstLsn).ThenBy(b => b.LastLsn)
            .ToList();

        var current = full.LastLsn;
        var point = full.FinishedAt;
        var fork = full.RecoveryForkId;
        foreach (var log in logs)
        {
            // Um log que começa no fork atual leva a cadeia para o novo (failover, SDD §16.8), como no RestorePlanner.
            if (log.RecoveryForkId != fork && log.FirstRecoveryForkId != fork)
                return new(BackupChainState.ForkMismatch, point, current, logs.Count, full.FinishedAt, lastLogAt);
            fork = log.RecoveryForkId;
            if (log.FirstLsn > current)
                return new(BackupChainState.Broken, point, current, logs.Count, full.FinishedAt, lastLogAt);
            current = log.LastLsn;
            point = log.FinishedAt;
        }
        return new(BackupChainState.Healthy, point, null, logs.Count, full.FinishedAt, lastLogAt);
    }
}
