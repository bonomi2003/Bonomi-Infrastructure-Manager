namespace Bonomi.BIM.Agent.SqlServer;

/// <summary>Política de backup (seção 6.6): completo diário em FullAtUtc, log a cada LogIntervalSeconds (0 = desligado).</summary>
public sealed record BackupPolicy(TimeOnly FullAtUtc, int LogIntervalSeconds);

/// <summary>Decide quais backups estão vencidos (SDD §14.3). Função pura.</summary>
public static class BackupScheduler
{
    public static IReadOnlyList<SqlBackupKind> Due(BackupPolicy policy, string recoveryModel, LastBackups last, DateTimeOffset now)
    {
        if (last.Full is null) return [SqlBackupKind.Full];

        var utc = now.ToUniversalTime();
        var todayAt = new DateTimeOffset(DateOnly.FromDateTime(utc.UtcDateTime).ToDateTime(policy.FullAtUtc), TimeSpan.Zero);
        var lastSlot = utc >= todayAt ? todayAt : todayAt.AddDays(-1);
        if (last.Full < lastSlot) return [SqlBackupKind.Full];

        if (policy.LogIntervalSeconds > 0
            && string.Equals(recoveryModel, "FULL", StringComparison.OrdinalIgnoreCase)
            && (last.Log is null || utc - last.Log >= TimeSpan.FromSeconds(policy.LogIntervalSeconds)))
            return [SqlBackupKind.Log];

        return [];
    }
}
