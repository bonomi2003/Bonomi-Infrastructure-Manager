namespace Bonomi.BIM.Contracts.Sync;

public sealed record SyncSecondaryRequest(Guid ServerId, string ShippingPath);

public sealed record CreateSyncGroupRequest(
    string Name, Guid PrimaryServerId, IReadOnlyList<string> Databases, IReadOnlyList<SyncSecondaryRequest> Secondaries,
    int SynchronizationIntervalSeconds = 30, int WarningLagSeconds = 120, int CriticalLagSeconds = 600);

/// <summary>Uma réplica = um banco em um secundário. LSN como texto (25 dígitos).</summary>
public sealed record ReplicaDto(
    Guid MemberId, Guid ServerId, string ServerName, string ShippingPath, string DatabaseName, string State, string? SqlState,
    int? LagSeconds, DateTimeOffset? RecoveryPoint, int PendingFiles, string? RestoredLsn, string? BlockReason, string? LastError,
    DateTimeOffset? ReportedAt);

public sealed record SyncGroupDto(
    Guid Id, string Name, Guid PrimaryServerId, string PrimaryServerName, IReadOnlyList<string> Databases, string State, bool IsPaused,
    int SynchronizationIntervalSeconds, int WarningLagSeconds, int CriticalLagSeconds, int? MaxLagSeconds, DateTimeOffset? LastSuccessfulRestoreAt,
    IReadOnlyList<ReplicaDto> Replicas, DateTimeOffset CreatedAt);

public sealed record SyncOperationDto(
    Guid Id, Guid MemberId, string ServerName, string DatabaseName, string Type, string FileName, string? FirstLsn, string? LastLsn,
    bool Succeeded, string? Message, DateTimeOffset OccurredAt);

// ---- Canal do agente (gRPC) ----

/// <summary>O que o agente deve fazer em um grupo (SDD §15.4). Primário: envia para Destinations. Secundário: restaura.</summary>
public sealed record SyncAssignment(
    Guid GroupId, string GroupName, string Role, IReadOnlyList<string> Databases, IReadOnlyList<string> Destinations, bool IsPaused,
    int SynchronizationIntervalSeconds);

public sealed record ReplicaStatusReport(
    string DatabaseName, string SqlState, decimal? RestoredLsn, DateTimeOffset? LastRestoredBackupFinishedAt, int PendingFiles,
    string? BlockReason, string? LastError);

public sealed record SyncOperationReport(
    string DatabaseName, string Type, string FileName, Guid? BackupSetUuid, decimal? FirstLsn, decimal? LastLsn, bool Succeeded,
    string? Message, DateTimeOffset OccurredAt);

public sealed record SyncStatusReport(Guid GroupId, IReadOnlyList<ReplicaStatusReport> Replicas, IReadOnlyList<SyncOperationReport> Operations);
