namespace Bonomi.BIM.Contracts.Databases;

/// <summary>LSNs como texto: numeric(25,0) não cabe em number do JavaScript.</summary>
public sealed record BackupChainDto(
    string State, DateTimeOffset? RecoveryPoint, string? BrokenAfterLsn, int LogsSinceFull, DateTimeOffset? LastFullAt, DateTimeOffset? LastLogAt);

public sealed record DatabaseDto(
    Guid Id, Guid ServerId, string ServerName, string InstanceName, string Name, string Version, string Edition, bool IsExpress,
    string State, string RecoveryModel, long DataSizeBytes, long LogSizeBytes, long? LogUsedBytes, int ActiveConnections,
    string ExpressLimitStatus, double ExpressUsagePercent, BackupChainDto BackupChain, DateTimeOffset ReportedAt,
    bool? AutoClose = null, bool? AutoShrink = null, string? PageVerify = null, IReadOnlyList<string>? OptionWarnings = null,
    int? BlockedSessions = null, int? LongestBlockSeconds = null, bool AutomaticEnabled = false);

/// <summary>Diagnóstico sob demanda (SDD §25, D29). Kind: queries | blocking | deadlocks. OrderBy (queries): cpu | duration | reads.</summary>
public sealed record SqlDiagnosticsRequest(string Kind, string? OrderBy = null);

/// <summary>Banco novo (SDD §25, D31).</summary>
public sealed record CreateDatabaseRequest(string Name, string? RecoveryModel = "FULL", string? Collation = null);

public sealed record BackupDto(
    Guid Id, Guid DatabaseId, Guid ServerId, string DatabaseName, string BackupType, string Status, string? FileName, long SizeBytes,
    string? Sha256, string FirstLsn, string LastLsn, DateTimeOffset StartedAt, DateTimeOffset FinishedAt, double DurationSeconds,
    string? Error, Guid? OperationId);

/// <summary>Type: Full | Log.</summary>
public sealed record RequestBackupRequest(string Type);

/// <summary>Teste de restauração em banco isolado (CT019, SDD §18.4).</summary>
public sealed record RestoreTestDto(Guid Id, string Status, string? RequestedBy, DateTimeOffset RequestedAt, DateTimeOffset? FinishedAt,
    string? FullFile, int? LogsApplied, DateTimeOffset? RecoveryPoint, string? CheckDb, long? Rows, int? DurationMs, string? Error);

/// <summary>Política de backup de um banco (SDD §19.2). Horários "HH:mm" em UTC; dia do teste de restauração em inglês (Sunday…) ou nulo.</summary>
public sealed record BackupPolicyDto(
    Guid DatabaseId, string DatabaseName, bool IsDefault, string FullAtUtc, bool FullEnabled, int LogIntervalSeconds, int DifferentialIntervalHours,
    int MonthlyDay, string MonthlyAtUtc, int FullRetentionDays, int DifferentialRetentionDays, int LogRetentionDays, int MonthlyRetentionMonths,
    bool RetentionEnabled, string? RestoreTestDay, string RestoreTestAtUtc, DateTimeOffset? UpdatedAt, string? UpdatedBy,
    bool AutomaticEnabled = false);

public sealed record SaveBackupPolicyRequest(
    string FullAtUtc, bool FullEnabled, int LogIntervalSeconds, int DifferentialIntervalHours, int MonthlyDay, string MonthlyAtUtc,
    int FullRetentionDays, int DifferentialRetentionDays, int LogRetentionDays, int MonthlyRetentionMonths, bool RetentionEnabled,
    string? RestoreTestDay, string RestoreTestAtUtc, bool AutomaticEnabled = false);

/// <summary>Política enviada ao agente pelo canal mTLS.</summary>
public sealed record AgentBackupPolicy(
    string InstanceName, string DatabaseName, string FullAtUtc, bool FullEnabled, int LogIntervalSeconds, int DifferentialIntervalHours,
    int MonthlyDay, string MonthlyAtUtc, int FullRetentionDays, int DifferentialRetentionDays, int LogRetentionDays, int MonthlyRetentionMonths,
    bool RetentionEnabled, bool AutomaticEnabled = false);

/// <summary>Restauração a ponto no tempo (SDD §20). Nome do banco novo opcional na pré-visualização (o BIM sugere).</summary>
public sealed record PointInTimeRestoreRequest(DateTimeOffset PointInTime, string? TargetDatabase);

public sealed record RecoveryWindowDto(DateTimeOffset? Earliest, DateTimeOffset? Latest);

public sealed record PointInTimeFileDto(string FileName, string Type, DateTimeOffset FinishedAt, long SizeBytes);

public sealed record PointInTimePlanDto(DateTimeOffset PointInTime, string TargetDatabase, bool UsesStopAt, IReadOnlyList<PointInTimeFileDto> Files, long TotalBytes);

public sealed record PointInTimeRestoreDto(Guid Id, string Status, string? RequestedBy, DateTimeOffset RequestedAt, DateTimeOffset? FinishedAt,
    DateTimeOffset? PointInTime, string? TargetDatabase, int? FilesRestored, string? CheckDb, long? Rows, int? DurationMs, string? Error);
