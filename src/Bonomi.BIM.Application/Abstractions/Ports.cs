using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.Application.Abstractions;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

/// <summary>Quem executa a operação e de onde (auditoria, seção 17).</summary>
/// <summary>Quem age. UserId e Roles vêm do token (aprovação com quatro olhos, SDD §16.5).</summary>
public sealed record Actor(string Name, string Origin, Guid? UserId = null, IReadOnlyCollection<string>? Roles = null);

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

/// <summary>Onde o servidor está em uso (grupo de sincronização, testemunha de failover); nulo se livre para remover.</summary>
public interface IServerUsage
{
    Task<string?> FindUsageAsync(Guid serverId, CancellationToken ct);
}

public sealed class NotFoundException(string message) : Exception(message);

public sealed class UnauthorizedAgentException() : Exception("Agente não autorizado.");

/// <summary>Conflito com o estado atual do recurso (HTTP 409).</summary>
public sealed class ConflictException(string message) : Exception(message);

public sealed class ForbiddenException(string message) : Exception(message);

/// <summary>Eventos em tempo real para o dashboard (RF010, SDD §13.5). Falhas de entrega não afetam o caso de uso.</summary>
public interface IRealtimeNotifier
{
    Task ServerChangedAsync(Bonomi.BIM.Contracts.Servers.ServerDto server, CancellationToken ct);
    Task ContainersChangedAsync(Guid serverId, CancellationToken ct);
    Task OperationChangedAsync(Bonomi.BIM.Contracts.Docker.OperationDto operation, CancellationToken ct);
    Task DatabasesChangedAsync(Guid serverId, CancellationToken ct);
    Task BackupRecordedAsync(Bonomi.BIM.Contracts.Databases.BackupDto backup, CancellationToken ct);
    Task SyncChangedAsync(Guid groupId, CancellationToken ct);
    Task FailoverChangedAsync(Guid failoverId, CancellationToken ct);
    Task ApplicationChangedAsync(Guid applicationId, CancellationToken ct);
    Task IncidentChangedAsync(Guid incidentId, CancellationToken ct);
}

public sealed class NullRealtimeNotifier : IRealtimeNotifier
{
    public static NullRealtimeNotifier Instance { get; } = new();
    public Task ServerChangedAsync(Bonomi.BIM.Contracts.Servers.ServerDto server, CancellationToken ct) => Task.CompletedTask;
    public Task ContainersChangedAsync(Guid serverId, CancellationToken ct) => Task.CompletedTask;
    public Task OperationChangedAsync(Bonomi.BIM.Contracts.Docker.OperationDto operation, CancellationToken ct) => Task.CompletedTask;
    public Task DatabasesChangedAsync(Guid serverId, CancellationToken ct) => Task.CompletedTask;
    public Task BackupRecordedAsync(Bonomi.BIM.Contracts.Databases.BackupDto backup, CancellationToken ct) => Task.CompletedTask;
    public Task SyncChangedAsync(Guid groupId, CancellationToken ct) => Task.CompletedTask;
    public Task FailoverChangedAsync(Guid failoverId, CancellationToken ct) => Task.CompletedTask;
    public Task ApplicationChangedAsync(Guid applicationId, CancellationToken ct) => Task.CompletedTask;
    public Task IncidentChangedAsync(Guid incidentId, CancellationToken ct) => Task.CompletedTask;
}
