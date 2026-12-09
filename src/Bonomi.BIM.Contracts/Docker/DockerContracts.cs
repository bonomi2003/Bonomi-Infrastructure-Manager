namespace Bonomi.BIM.Contracts.Docker;

public sealed record ContainerDto(
    Guid Id, Guid ServerId, string ServerName, string ShortId, string Name, string Image, string State, string? Status,
    DateTimeOffset? StartedAt, double? CpuPercent, long? MemoryBytes, DateTimeOffset ReportedAt);

/// <summary>Resposta 202 das operações assíncronas (seção 15 da especificação).</summary>
public sealed record OperationAcceptedDto(Guid OperationId, string Status, string OperationType, string Message);

/// <summary>Histórico de comandos (RF034).</summary>
public sealed record OperationDto(
    Guid Id, Guid? ServerId, string OperationType, string Status, string? Target, string? RequestedBy,
    DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt, string? Result, string? Error);
