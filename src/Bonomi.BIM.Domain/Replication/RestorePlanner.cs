namespace Bonomi.BIM.Domain.Replication;

public enum RestorePlanOutcome { UpToDate, Ready, Blocked }

public enum ChainBreakReason { MissingLog, RecoveryForkMismatch }

public sealed record RestorePlan(
    RestorePlanOutcome Outcome,
    IReadOnlyList<BackupFileMetadata> FilesToRestore,
    IReadOnlyList<BackupFileMetadata> RejectedFiles,
    ChainBreakReason? BreakReason,
    decimal ExpectedNextFirstLsn,
    DateTimeOffset? RecoveryPointAfterRestore);

/// <summary>
/// Planeja a restauração contínua de logs em uma réplica (RF087, RF088, RF091; CT008, CT009, CT010).
/// Regra: o próximo log aplicável é aquele com FirstLsn &lt;= LSN atual &lt; LastLsn.
/// Após o completo, o LSN atual é o LastLsn do completo; após cada log, é o LastLsn do log.
/// </summary>
public static class RestorePlanner
{
    public static RestorePlan Plan(BackupFileMetadata baseFull, decimal? restoredUpToLsn, IEnumerable<BackupFileMetadata> availableLogs)
    {
        if (baseFull.Type != BackupType.Full) throw new DomainException("A base da réplica deve ser um backup completo.");
        if (!baseFull.ChecksumVerified) throw new DomainException("Backup completo com checksum inválido.");

        var logs = availableLogs.Where(l => l.Type == BackupType.TransactionLog).ToList();
        var rejected = logs.Where(l => !l.ChecksumVerified).ToList();
        var remaining = logs.Where(l => l.ChecksumVerified)
            .DistinctBy(l => (l.FirstLsn, l.LastLsn, l.RecoveryForkId))
            .OrderBy(l => l.FirstLsn).ThenBy(l => l.LastLsn)
            .ToList();

        var current = restoredUpToLsn ?? baseFull.LastLsn;
        var fork = baseFull.RecoveryForkId;
        var toRestore = new List<BackupFileMetadata>();
        ChainBreakReason? breakReason = null;

        while (true)
        {
            remaining.RemoveAll(l => l.LastLsn <= current); // já coberto ou já restaurado
            var next = remaining.FirstOrDefault(l => l.FirstLsn <= current && l.LastLsn > current);
            if (next is null)
            {
                if (remaining.Count > 0) breakReason = ChainBreakReason.MissingLog;
                break;
            }
            if (next.RecoveryForkId != fork && next.FirstRecoveryForkId != fork)
            {
                breakReason = ChainBreakReason.RecoveryForkMismatch;
                break;
            }
            toRestore.Add(next);
            current = next.LastLsn;
            fork = next.RecoveryForkId; // um log que cruza o fork leva a cadeia para o novo (failover, SDD §16.8)
        }

        var outcome = breakReason is not null ? RestorePlanOutcome.Blocked
            : toRestore.Count == 0 ? RestorePlanOutcome.UpToDate
            : RestorePlanOutcome.Ready;

        return new RestorePlan(outcome, toRestore, rejected, breakReason, current, toRestore.LastOrDefault()?.FinishedAt);
    }
}
