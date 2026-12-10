namespace Bonomi.BIM.Contracts.Docker;

public sealed record ContainerDto(
    Guid Id, Guid ServerId, string ServerName, string ShortId, string Name, string Image, string State, string? Status,
    DateTimeOffset? StartedAt, double? CpuPercent, long? MemoryBytes, DateTimeOffset ReportedAt,
    int? RestartCount = null, int RestartsInWindow = 0, bool RestartLoop = false, string? RestartPolicy = null,
    string? ComposeProject = null, string? ComposeService = null, string? Ports = null, string? Networks = null, string? Mounts = null,
    double? CpuLimit = null, long? MemoryLimitBytes = null);

/// <summary>Logs sob demanda (SDD §24, D20).</summary>
public sealed record ContainerLogsRequest(int Tail = 200, int? SinceMinutes = null);

/// <summary>Edição do container (SDD §24, D26). Nulo = manter.</summary>
public sealed record ContainerSettingsRequest(double? Cpus, int? MemoryMb, string? RestartPolicy);

/// <summary>Stack do Compose (SDD §24, D25).</summary>
public sealed record DockerStackDto(Guid ServerId, string ServerName, string Project, string State, IReadOnlyList<ContainerDto> Containers);

/// <summary>Resposta 202 das operações assíncronas (seção 15 da especificação).</summary>
public sealed record OperationAcceptedDto(Guid OperationId, string Status, string OperationType, string Message);

/// <summary>Histórico de comandos (RF034).</summary>
public sealed record OperationDto(
    Guid Id, Guid? ServerId, string OperationType, string Status, string? Target, string? RequestedBy,
    DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt, string? Result, string? Error);
