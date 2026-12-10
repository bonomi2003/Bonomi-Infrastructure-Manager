namespace Bonomi.BIM.Domain.Databases;

/// <summary>
/// Valores da política de backup de um banco (SDD §19.2, seção 6.6). Intervalo 0 ou dia 0 desligam o tipo;
/// <see cref="RestoreTestDay"/> nulo desliga o teste de restauração periódico (§19.3).
/// </summary>
public sealed record BackupPolicyValues(
    TimeOnly FullAtUtc, bool FullEnabled, int LogIntervalSeconds, int DifferentialIntervalHours, int MonthlyDay, TimeOnly MonthlyAtUtc,
    int FullRetentionDays, int DifferentialRetentionDays, int LogRetentionDays, int MonthlyRetentionMonths, bool RetentionEnabled,
    DayOfWeek? RestoreTestDay, TimeOnly RestoreTestAtUtc, bool AutomaticEnabled = false)
{
    /// <summary>Política inicial do Fiado Digital (seção 6.6). A limpeza automática começa desligada: apagar backup é irreversível.</summary>
    public static readonly BackupPolicyValues Default = new(
        new TimeOnly(2, 0), true, 30, 6, 1, new TimeOnly(3, 0), 30, 7, 7, 12, false, DayOfWeek.Sunday, new TimeOnly(4, 0));

    public void Validate()
    {
        if (LogIntervalSeconds != 0 && LogIntervalSeconds is < 15 or > 3600)
            throw new DomainException("Intervalo do log deve ser 0 (desligado) ou entre 15 s e 1 h.");
        if (DifferentialIntervalHours is < 0 or > 24) throw new DomainException("Intervalo do diferencial deve ser entre 0 (desligado) e 24 h.");
        if (MonthlyDay is < 0 or > 31) throw new DomainException("Dia do backup mensal deve ser entre 0 (desligado) e 31.");
        if (FullRetentionDays < 1 || DifferentialRetentionDays < 1 || LogRetentionDays < 1 || MonthlyRetentionMonths < 1)
            throw new DomainException("Retenções precisam ser de pelo menos 1 dia (ou 1 mês para o mensal).");
        if (LogRetentionDays > FullRetentionDays)
            throw new DomainException("A retenção dos logs não pode passar a dos completos: os logs dependem de um completo.");
    }
}

/// <summary>Política gravada para um banco, identificada por servidor + instância + nome (sobrevive à reconstrução do banco).</summary>
public sealed class BackupPolicySettings
{
    private BackupPolicySettings() { }

    public Guid Id { get; private set; }
    public Guid ServerId { get; private set; }
    public string InstanceName { get; private set; } = "";
    public string DatabaseName { get; private set; } = "";
    public TimeOnly FullAtUtc { get; private set; }
    public bool FullEnabled { get; private set; }
    public int LogIntervalSeconds { get; private set; }
    public int DifferentialIntervalHours { get; private set; }
    public int MonthlyDay { get; private set; }
    public TimeOnly MonthlyAtUtc { get; private set; }
    public int FullRetentionDays { get; private set; }
    public int DifferentialRetentionDays { get; private set; }
    public int LogRetentionDays { get; private set; }
    public int MonthlyRetentionMonths { get; private set; }
    public bool RetentionEnabled { get; private set; }
    /// <summary>Backup automático pelo agente (SDD §30, D55): opt-in por banco, desligado por padrão.</summary>
    public bool AutomaticEnabled { get; private set; }
    public DayOfWeek? RestoreTestDay { get; private set; }
    public TimeOnly RestoreTestAtUtc { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public BackupPolicyValues Values => new(FullAtUtc, FullEnabled, LogIntervalSeconds, DifferentialIntervalHours, MonthlyDay, MonthlyAtUtc,
        FullRetentionDays, DifferentialRetentionDays, LogRetentionDays, MonthlyRetentionMonths, RetentionEnabled, RestoreTestDay, RestoreTestAtUtc, AutomaticEnabled);

    public static BackupPolicySettings Create(Guid serverId, string instanceName, string databaseName, BackupPolicyValues values, string by, DateTimeOffset now)
    {
        var p = new BackupPolicySettings { Id = Guid.CreateVersion7(now), ServerId = serverId, InstanceName = instanceName, DatabaseName = databaseName };
        p.Apply(values, by, now);
        return p;
    }

    public void Apply(BackupPolicyValues v, string by, DateTimeOffset now)
    {
        v.Validate();
        (FullAtUtc, FullEnabled, LogIntervalSeconds, DifferentialIntervalHours, MonthlyDay, MonthlyAtUtc) =
            (v.FullAtUtc, v.FullEnabled, v.LogIntervalSeconds, v.DifferentialIntervalHours, v.MonthlyDay, v.MonthlyAtUtc);
        (FullRetentionDays, DifferentialRetentionDays, LogRetentionDays, MonthlyRetentionMonths, RetentionEnabled) =
            (v.FullRetentionDays, v.DifferentialRetentionDays, v.LogRetentionDays, v.MonthlyRetentionMonths, v.RetentionEnabled);
        (RestoreTestDay, RestoreTestAtUtc, AutomaticEnabled) = (v.RestoreTestDay, v.RestoreTestAtUtc, v.AutomaticEnabled);
        UpdatedAt = now;
        UpdatedBy = by;
    }
}

/// <summary>Agenda do teste de restauração semanal (SDD §19.3, RF077). Função pura.</summary>
public static class RestoreTestSchedule
{
    /// <summary>Último horário agendado até <paramref name="now"/>, ou nulo se o teste está desligado.</summary>
    public static DateTimeOffset? LastSlot(BackupPolicyValues p, DateTimeOffset now)
    {
        if (p.RestoreTestDay is not { } day) return null;
        var utc = now.ToUniversalTime();
        var date = DateOnly.FromDateTime(utc.UtcDateTime);
        var back = ((int)date.DayOfWeek - (int)day + 7) % 7;
        var slot = new DateTimeOffset(date.AddDays(-back).ToDateTime(p.RestoreTestAtUtc), TimeSpan.Zero);
        return slot > utc ? slot.AddDays(-7) : slot;
    }

    /// <summary>Vence quando passou o horário da semana e nenhum teste foi pedido desde então.</summary>
    public static bool IsDue(BackupPolicyValues p, DateTimeOffset? lastRequestedAt, DateTimeOffset now)
        => LastSlot(p, now) is { } slot && (lastRequestedAt is null || lastRequestedAt < slot);
}
