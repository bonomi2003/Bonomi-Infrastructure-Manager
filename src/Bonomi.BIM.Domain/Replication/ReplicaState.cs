namespace Bonomi.BIM.Domain.Replication;

/// <summary>Motivos de bloqueio que o secundário reporta (SDD §15.4).</summary>
public static class ReplicaBlockReasons
{
    public const string MissingLog = "MissingLog";
    public const string RecoveryForkMismatch = "RecoveryForkMismatch";
    /// <summary>O banco existe ONLINE no secundário: o agente se recusa a restaurar por cima (RF097).</summary>
    public const string DatabaseOnline = "DatabaseOnline";
    public const string NoFullBackup = "NoFullBackup";

    public static bool BreaksChain(string? reason) => reason is MissingLog or RecoveryForkMismatch;
    public static bool NeedsIntervention(string? reason) => reason is DatabaseOnline;
}

/// <summary>Retrato de um banco no secundário, enviado pelo agente a cada ciclo.</summary>
public sealed record ReplicaReport(
    string DatabaseName, string SqlState, decimal? RestoredLsn, DateTimeOffset? LastRestoredBackupFinishedAt,
    int PendingFiles, string? BlockReason, string? LastError);

/// <summary>Estado atual de uma réplica: um por (membro, banco) (SDD §15.3).</summary>
public sealed class ReplicaState
{
    private ReplicaState() { }

    public Guid Id { get; private set; }
    public Guid GroupId { get; private set; }
    public Guid MemberId { get; private set; }
    public Guid ServerId { get; private set; }
    public string DatabaseName { get; private set; } = "";
    public string SqlState { get; private set; } = "";
    public decimal? RestoredLsn { get; private set; }
    public DateTimeOffset? LastRestoredBackupFinishedAt { get; private set; }
    public int PendingFiles { get; private set; }
    public string? BlockReason { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset ReportedAt { get; private set; }

    public static ReplicaState Create(Guid groupId, Guid memberId, Guid serverId, ReplicaReport r, DateTimeOffset now)
    {
        var s = new ReplicaState { Id = Guid.CreateVersion7(now), GroupId = groupId, MemberId = memberId, ServerId = serverId, DatabaseName = Clip(r.DatabaseName.Trim(), 128)! };
        s.Apply(r, now);
        return s;
    }

    public void Apply(ReplicaReport r, DateTimeOffset now)
    {
        SqlState = Clip(r.SqlState, 30) ?? "";
        RestoredLsn = r.RestoredLsn;
        LastRestoredBackupFinishedAt = r.LastRestoredBackupFinishedAt;
        PendingFiles = Math.Max(0, r.PendingFiles);
        BlockReason = Clip(r.BlockReason, 50);
        LastError = Clip(r.LastError, 1000);
        ReportedAt = now;
    }

    private static string? Clip(string? v, int max) => v is null ? null : v.Length <= max ? v : v[..max];
}

public static class ReplicaHealth
{
    /// <summary>Sem relatório há mais de 3 ciclos + 30 s, o secundário é considerado desconectado (CT006).</summary>
    public static TimeSpan StaleAfter(ReplicationGroup g) => TimeSpan.FromSeconds(3 * g.SynchronizationIntervalSeconds + 30);

    public static SynchronizationStatus Evaluate(ReplicationGroup g, ReplicaState? s, DateTimeOffset now)
    {
        if (s is null)
            return new SynchronizationStatus(g.IsPaused ? SynchronizationState.Paused : SynchronizationState.Initializing, null, null);

        return SynchronizationStateEvaluator.Evaluate(new SynchronizationSnapshot(
            IsInitialized: true,
            IsPaused: g.IsPaused,
            FailoverInProgress: false,
            Rebuilding: false,
            SecondaryReachable: now - s.ReportedAt <= StaleAfter(g),
            ChainIntact: !ReplicaBlockReasons.BreaksChain(s.BlockReason),
            HasUnrecoverableError: ReplicaBlockReasons.NeedsIntervention(s.BlockReason),
            PendingFiles: s.PendingFiles,
            LastRestoredLogFinishedAt: s.RestoredLsn is null ? null : s.LastRestoredBackupFinishedAt), g.Lag, now);
    }

    private static int Severity(SynchronizationState s) => s switch
    {
        SynchronizationState.Failed => 10,
        SynchronizationState.Critical => 9,
        SynchronizationState.Disconnected => 8,
        SynchronizationState.FailoverInProgress => 7,
        SynchronizationState.Rebuilding => 6,
        SynchronizationState.Delayed => 5,
        SynchronizationState.Initializing => 4,
        SynchronizationState.Synchronizing => 3,
        SynchronizationState.Paused => 2,
        SynchronizationState.Healthy => 1,
        _ => 0
    };

    public static SynchronizationState Worst(IEnumerable<SynchronizationState> states)
        => states.DefaultIfEmpty(SynchronizationState.NotConfigured).MaxBy(Severity);
}

public enum ReplicationOperationType { Initialize, Restore, Rejected }

/// <summary>Histórico da sincronização (RF094). Idempotente por (membro, chave) (CT010).</summary>
public sealed class ReplicationOperation
{
    private ReplicationOperation() { }

    public Guid Id { get; private set; }
    public Guid GroupId { get; private set; }
    public Guid MemberId { get; private set; }
    public string DatabaseName { get; private set; } = "";
    public ReplicationOperationType Type { get; private set; }
    public string FileName { get; private set; } = "";
    public Guid? BackupSetUuid { get; private set; }
    public decimal? FirstLsn { get; private set; }
    public decimal? LastLsn { get; private set; }
    public bool Succeeded { get; private set; }
    public string? Message { get; private set; }
    public DateTimeOffset OccurredAt { get; private set; }
    public DateTimeOffset RecordedAt { get; private set; }
    public string IdempotencyKey { get; private set; } = "";

    public static ReplicationOperation Create(Guid groupId, Guid memberId, string databaseName, ReplicationOperationType type, string fileName,
        Guid? backupSetUuid, decimal? firstLsn, decimal? lastLsn, bool succeeded, string? message, DateTimeOffset occurredAt, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(databaseName)) throw new DomainException("Banco obrigatório.");
        var file = Path.GetFileName(fileName ?? "");
        if (file.Length > 260) file = file[..260];
        var db = databaseName.Trim();
        return new ReplicationOperation
        {
            Id = Guid.CreateVersion7(now), GroupId = groupId, MemberId = memberId, DatabaseName = db, Type = type, FileName = file,
            BackupSetUuid = backupSetUuid, FirstLsn = firstLsn, LastLsn = lastLsn, Succeeded = succeeded,
            Message = message is null ? null : message.Length <= 1000 ? message : message[..1000],
            OccurredAt = occurredAt, RecordedAt = now,
            IdempotencyKey = $"{type}:{db}:{(backupSetUuid is { } u ? u.ToString("N") : file)}"
        };
    }
}
