using System.Globalization;

namespace Bonomi.BIM.Domain.Replication;

/// <summary>Arquivos a restaurar, em ordem, para chegar ao ponto pedido. <see cref="StopAt"/> nulo: o ponto é o fim da base.</summary>
public sealed record PointInTimePlan(IReadOnlyList<BackupRecord> Files, DateTimeOffset? StopAt, DateTimeOffset Target)
{
    public long TotalBytes => Files.Sum(f => f.SizeBytes);
}

/// <summary>Período em que qualquer ponto é recuperável pela cadeia registrada.</summary>
public sealed record RecoveryWindow(DateTimeOffset Earliest, DateTimeOffset Latest);

/// <summary>
/// Restauração a ponto no tempo (RF074, SDD §20.2): completo (ou mensal COPY_ONLY) mais novo antes do alvo, diferencial
/// da mesma base se houver, e logs contíguos por LSN até o que contém o alvo, aplicado com STOPAT. Função pura.
/// </summary>
public static class PointInTimePlanner
{
    public static PointInTimePlan Plan(IEnumerable<BackupRecord> backups, DateTimeOffset target)
    {
        var verified = backups.Where(b => b.Status == BackupRecordStatus.Verified).ToList();
        var bases = verified.Where(b => b.BackupType is BackupType.Full or BackupType.Monthly).ToList();
        if (bases.Count == 0) throw new DomainException("Não há backup completo verificado deste banco.");
        var baseFull = bases.Where(b => b.FinishedAt <= target).MaxBy(b => b.FinishedAt)
            ?? throw new DomainException($"O ponto pedido é antes do primeiro backup completo ({F(bases.Min(b => b.FinishedAt))}).");

        var files = new List<BackupRecord> { baseFull };
        if (baseFull.FinishedAt == target) return new(files, null, target);

        var diff = baseFull.BackupType == BackupType.Full
            ? verified.Where(b => b.BackupType == BackupType.Differential && b.DatabaseBackupLsn == baseFull.CheckpointLsn
                                  && b.FinishedAt <= target && b.LastLsn > baseFull.LastLsn).MaxBy(b => b.FinishedAt)
            : null;
        if (diff is not null) files.Add(diff);
        if ((diff ?? baseFull).FinishedAt == target) return new(files, null, target);

        var current = (diff ?? baseFull).LastLsn;
        var fork = (diff ?? baseFull).RecoveryForkId;
        var pointReached = (diff ?? baseFull).FinishedAt;
        // Logs anteriores à base são de outra encarnação do banco (recriado) e não entram, mesmo com LSN maior.
        var logs = verified.Where(b => b.BackupType == BackupType.TransactionLog && b.LastLsn > current && b.FinishedAt >= pointReached)
            .DistinctBy(b => (b.FirstLsn, b.LastLsn, b.RecoveryForkId)).OrderBy(b => b.FirstLsn).ThenBy(b => b.LastLsn).ToList();
        foreach (var log in logs)
        {
            if (log.LastLsn <= current) continue;
            if (log.FirstLsn > current)
                throw new DomainException($"Há uma lacuna nos logs entre {F(pointReached)} e {F(log.StartedAt)}: pontos depois de {F(pointReached)} não são recuperáveis por esta cadeia.");
            if (log.RecoveryForkId != fork && log.FirstRecoveryForkId != fork)
                throw new DomainException($"Os logs depois de {F(pointReached)} são de outro recovery fork (failover): escolha um ponto depois do completo seguinte.");
            files.Add(log);
            current = log.LastLsn;
            fork = log.RecoveryForkId;
            pointReached = log.FinishedAt;
            if (log.FinishedAt >= target) return new(files, target, target);
        }
        throw new DomainException($"O ponto pedido é depois do último log registrado. O ponto mais recente recuperável é {F(pointReached)}.");
    }

    /// <summary>Do completo verificado mais antigo até o fim da cadeia contígua do completo mais novo; nulo sem completo.</summary>
    public static RecoveryWindow? Window(IEnumerable<BackupRecord> backups)
    {
        var list = backups.ToList();
        var bases = list.Where(b => b.Status == BackupRecordStatus.Verified && b.BackupType is BackupType.Full or BackupType.Monthly).ToList();
        if (bases.Count == 0) return null;
        var latest = BackupChainAnalyzer.Analyze(list).RecoveryPoint ?? bases.Max(b => b.FinishedAt);
        return new(bases.Min(b => b.FinishedAt), latest);
    }

    private static string F(DateTimeOffset t) => t.UtcDateTime.ToString("dd/MM/yyyy HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}
