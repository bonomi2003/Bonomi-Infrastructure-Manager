namespace Bonomi.BIM.Contracts.Agents;

/// <summary>CsrPem (opcional): CSR PKCS#10 em PEM para emissão do certificado mTLS do agente.</summary>
public sealed record EnrollAgentRequest(Guid ServerId, string EnrollmentToken, string AgentVersion, string? CsrPem = null);

public sealed record EnrollAgentResponse(
    Guid AgentId, string Credential, int HeartbeatIntervalSeconds,
    string? CertificatePem = null, string? CaCertificatePem = null, DateTimeOffset? CertificateExpiresAt = null);

public sealed record MetricsPayload(
    double CpuPercent, double MemoryPercent, double DiskPercent, long NetworkInBytesPerSec, long NetworkOutBytesPerSec,
    DateTimeOffset? CollectedAt = null);

public sealed record HeartbeatRequest(
    string? OperatingSystem, int? CpuCount, long? MemoryBytes, long? StorageBytes, string? AgentVersion, MetricsPayload? Metrics)
{
    public static HeartbeatRequest Empty { get; } = new(null, null, null, null, null, null);
}

public sealed record HeartbeatResponse(DateTimeOffset ReceivedAt, int PendingCommands);

public sealed record RevokeAgentRequest(string Reason);

public static class AgentHeaders
{
    public const string AgentId = "X-Bim-Agent-Id";
}

/// <summary>Comando entregue ao agente. Type é um nome da lista fechada de comandos (RNF023).</summary>
public sealed record AgentCommandEnvelope(Guid Id, string Type, string Payload, string IdempotencyKey, DateTimeOffset ExpiresAt);

public sealed record AgentCommandResult(Guid CommandId, bool Succeeded, string? Result, string? Error)
{
    public static AgentCommandResult Success(Guid id, string result) => new(id, true, result, null);
    public static AgentCommandResult Failure(Guid id, string error) => new(id, false, null, error);
}

/// <summary>Container reportado pelo agente (inventário Docker, SDD §13.2).</summary>
public sealed record ContainerReport(
    string ContainerId, string Name, string Image, string? State, string? Status,
    DateTimeOffset? StartedAt, double? CpuPercent, long? MemoryBytes, ContainerReportDetails? Details = null);

/// <summary>Detalhes do inspect (SDD §24, D22).</summary>
public sealed record ContainerReportDetails(
    int? RestartCount, string? RestartPolicy, string? ComposeProject, string? ComposeService,
    string? Ports, string? Networks, string? Mounts, double? CpuLimit, long? MemoryLimitBytes);

/// <summary>Banco reportado pelo agente (SDD §14.2). EngineEdition 4 = Express.</summary>
public sealed record DatabaseReport(
    string InstanceName, string Version, string Edition, int EngineEdition, string Name, string State, string RecoveryModel,
    long DataSizeBytes, long LogSizeBytes, long? LogUsedBytes, int ActiveConnections,
    bool? AutoClose = null, bool? AutoShrink = null, string? PageVerify = null, int? BlockedSessions = null, int? LongestBlockSeconds = null);

/// <summary>Resultado de um backup executado pelo agente (SDD §14.3). BackupType: Full | TransactionLog.</summary>
public sealed record BackupReport(
    string InstanceName, string DatabaseName, string BackupType, bool Succeeded, string? Error,
    string? FileName, string? FilePath, long SizeBytes, string? Sha256,
    decimal FirstLsn, decimal LastLsn, decimal CheckpointLsn, decimal DatabaseBackupLsn,
    Guid? RecoveryForkId, Guid? FirstRecoveryForkId, Guid? BackupSetUuid,
    DateTimeOffset StartedAt, DateTimeOffset FinishedAt, Guid? CommandId = null, string? TransferError = null)
{
    public static BackupReport Failure(string instance, string database, string type, string error, DateTimeOffset at, Guid? commandId = null)
        => new(instance, database, type, false, error, null, null, 0, null, 0, 0, 0, 0, null, null, null, at, at, commandId);
}

/// <summary>Pacotes do agente servidos pelo próprio BIM (SDD §29, D48–D49).</summary>
public sealed record AgentPackageDto(string File, string Runtime, long Size, string Sha256);

public sealed record AgentPackageListDto(string? Version, IReadOnlyList<AgentPackageDto> Packages);
