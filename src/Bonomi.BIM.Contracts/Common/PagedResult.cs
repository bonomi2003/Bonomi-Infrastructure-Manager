namespace Bonomi.BIM.Contracts.Common;

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

/// <summary>Resposta padrão de operações assíncronas (HTTP 202, seção 15).</summary>
public sealed record OperationAccepted(Guid OperationId, string Status, string OperationType, string Message);
