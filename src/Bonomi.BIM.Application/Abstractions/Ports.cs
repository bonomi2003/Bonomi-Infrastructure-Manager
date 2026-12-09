using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.Application.Abstractions;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

/// <summary>Quem executa a operação e de onde (auditoria, seção 17).</summary>
public sealed record Actor(string Name, string Origin);

public sealed record AuditRecord(string Actor, string Origin, string Action, string Target, string Result, string? Details, DateTimeOffset At);

public interface IAuditLog
{
    Task RecordAsync(AuditRecord record, CancellationToken ct);
}

public interface IServerRepository
{
    Task AddAsync(Server server, CancellationToken ct);
    Task<Server?> GetAsync(Guid id, CancellationToken ct);
    Task<Server?> GetByAgentIdAsync(Guid agentId, CancellationToken ct);
    Task<IReadOnlyList<Server>> ListAsync(Guid? environmentId, int skip, int take, CancellationToken ct);
    Task<int> CountAsync(Guid? environmentId, CancellationToken ct);
    Task AddMetricAsync(ServerMetricSample sample, CancellationToken ct);
    Task<IReadOnlyList<ServerMetricSample>> GetRecentMetricsAsync(Guid serverId, int take, CancellationToken ct);
    Task SaveChangesAsync(CancellationToken ct);
}

public sealed class NotFoundException(string message) : Exception(message);

public sealed class UnauthorizedAgentException() : Exception("Agente não autorizado.");
