namespace Bonomi.BIM.Agent.SqlServer;

/// <summary>
/// Política de backup de um banco (seção 6.6, SDD §14.3 e §19.2). O BIM envia a política por banco; sem ela vale o
/// padrão do agente. Intervalo 0 ou dia 0 desligam o tipo.
/// </summary>
public sealed record BackupPolicy(
    TimeOnly FullAtUtc, int LogIntervalSeconds,
    int DifferentialIntervalHours = 0, int MonthlyDay = 0, TimeOnly MonthlyAtUtc = default, bool FullEnabled = true)
{
    public int FullRetentionDays { get; init; } = 30;
    public int DifferentialRetentionDays { get; init; } = 7;
    public int LogRetentionDays { get; init; } = 7;
    public int MonthlyRetentionMonths { get; init; } = 12;
    /// <summary>Limpeza automática dos arquivos vencidos (RF072).</summary>
    public bool RetentionEnabled { get; init; }
    /// <summary>Backup automático ligado no painel do BIM (SDD §30, D55).</summary>
    public bool AutomaticEnabled { get; init; }
}

/// <summary>Decide quais backups estão vencidos (SDD §14.3, §19.2). Função pura; um tipo por ciclo, em ordem de prioridade.</summary>
public static class BackupScheduler
{
    public static IReadOnlyList<SqlBackupKind> Due(BackupPolicy policy, string recoveryModel, LastBackups last, DateTimeOffset now)
    {
        if (last.Full is null) return [SqlBackupKind.Full]; // sem base não há cadeia nem diferencial

        var utc = now.ToUniversalTime();
        if (policy.FullEnabled)
        {
            var todayAt = new DateTimeOffset(DateOnly.FromDateTime(utc.UtcDateTime).ToDateTime(policy.FullAtUtc), TimeSpan.Zero);
            var lastSlot = utc >= todayAt ? todayAt : todayAt.AddDays(-1);
            if (last.Full < lastSlot) return [SqlBackupKind.Full];
        }

        if (policy.MonthlyDay > 0)
        {
            var slot = MonthlySlot(policy, utc.Year, utc.Month);
            if (utc < slot) slot = MonthlySlot(policy, utc.AddMonths(-1).Year, utc.AddMonths(-1).Month);
            if (last.Monthly is null || last.Monthly < slot) return [SqlBackupKind.Monthly];
        }

        if (policy.DifferentialIntervalHours > 0)
        {
            var since = last.Differential is { } d && d > last.Full ? d : last.Full.Value;
            if (utc - since >= TimeSpan.FromHours(policy.DifferentialIntervalHours)) return [SqlBackupKind.Differential];
        }

        if (policy.LogIntervalSeconds > 0
            && string.Equals(recoveryModel, "FULL", StringComparison.OrdinalIgnoreCase)
            && (last.Log is null || utc - last.Log >= TimeSpan.FromSeconds(policy.LogIntervalSeconds)))
            return [SqlBackupKind.Log];

        return [];
    }

    private static DateTimeOffset MonthlySlot(BackupPolicy p, int year, int month)
    {
        var day = Math.Min(p.MonthlyDay, DateTime.DaysInMonth(year, month));
        return new DateTimeOffset(new DateOnly(year, month, day).ToDateTime(p.MonthlyAtUtc), TimeSpan.Zero);
    }
}

public sealed record BackupFileInfo(string Path, SqlBackupKind Kind, DateTimeOffset FinishedAt);

/// <summary>
/// Retenção que preserva a cadeia (SDD §19.2, RF072). Fica tudo o que é necessário para recuperar qualquer ponto
/// dentro da retenção de logs: o completo mais novo anterior ao corte (âncora) e tudo depois dele. Fora disso, cada tipo
/// segue a própria retenção. Sem completo, nada é apagado; o completo mais novo nunca é apagado.
/// </summary>
public static class RetentionPlanner
{
    public static IReadOnlyList<BackupFileInfo> FilesToDelete(IReadOnlyList<BackupFileInfo> files, BackupPolicy policy, DateTimeOffset now)
    {
        var fulls = files.Where(f => f.Kind == SqlBackupKind.Full).OrderBy(f => f.FinishedAt).ToList();
        if (fulls.Count == 0) return [];

        var cutoff = now.AddDays(-policy.LogRetentionDays);
        var anchor = fulls.LastOrDefault(f => f.FinishedAt <= cutoff) ?? fulls[0];
        var newest = fulls[^1];

        return files.Where(f => f.Kind switch
        {
            SqlBackupKind.Monthly => f.FinishedAt < now.AddMonths(-policy.MonthlyRetentionMonths),
            SqlBackupKind.Full => f != anchor && f != newest && f.FinishedAt < now.AddDays(-policy.FullRetentionDays),
            SqlBackupKind.Differential => f.FinishedAt < anchor.FinishedAt && f.FinishedAt < now.AddDays(-policy.DifferentialRetentionDays),
            SqlBackupKind.Log => f.FinishedAt < anchor.FinishedAt,
            _ => false,
        }).ToList();
    }
}
