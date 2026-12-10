namespace Bonomi.BIM.Domain.Replication;

/// <summary>Monthly: completo COPY_ONLY fora da cadeia (SDD §19.2).</summary>
public enum BackupType { Full, Differential, TransactionLog, Monthly }

/// <summary>
/// Metadados de um arquivo de backup obtidos de RESTORE HEADERONLY e da verificação de checksum.
/// A cadeia é validada por LSN e recovery fork, nunca pelo nome do arquivo (seção 7.3).
/// </summary>
public sealed record BackupFileMetadata(
    Guid Id,
    BackupType Type,
    string FileName,
    decimal FirstLsn,
    decimal LastLsn,
    Guid RecoveryForkId,
    DateTimeOffset FinishedAt,
    bool ChecksumVerified)
{
    /// <summary>Fork em que o log começa. Difere de <see cref="RecoveryForkId"/> no primeiro log depois de um RECOVERY (failover).</summary>
    public Guid? FirstRecoveryForkId { get; init; }
}
