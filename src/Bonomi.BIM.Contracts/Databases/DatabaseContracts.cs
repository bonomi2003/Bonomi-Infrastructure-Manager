namespace Bonomi.BIM.Contracts.Databases;

/// <summary>LSNs como texto: numeric(25,0) não cabe em number do JavaScript.</summary>
public sealed record BackupChainDto(
    string State, DateTimeOffset? RecoveryPoint, string? BrokenAfterLsn, int LogsSinceFull, DateTimeOffset? LastFullAt, DateTimeOffset? LastLogAt);

public sealed record DatabaseDto(
    Guid Id, Guid ServerId, string ServerName, string InstanceName, string Name, string Version, string Edition, bool IsExpress,
    string State, string RecoveryModel, long DataSizeBytes, long LogSizeBytes, long? LogUsedBytes, int ActiveConnections,
    string ExpressLimitStatus, double ExpressUsagePercent, BackupChainDto BackupChain, DateTimeOffset ReportedAt);

public sealed record BackupDto(
    Guid Id, Guid DatabaseId, Guid ServerId, string DatabaseName, string BackupType, string Status, string? FileName, long SizeBytes,
    string? Sha256, string FirstLsn, string LastLsn, DateTimeOffset StartedAt, DateTimeOffset FinishedAt, double DurationSeconds,
    string? Error, Guid? OperationId);

/// <summary>Type: Full | Log.</summary>
public sealed record RequestBackupRequest(string Type);
