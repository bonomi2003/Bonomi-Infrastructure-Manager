using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Domain.Audit;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.UnitTests.Application;

internal sealed class FakeClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = now;
}

internal sealed class InMemoryServerRepository : IServerRepository
{
    public List<Server> Servers { get; } = new();
    public List<ServerMetricSample> Metrics { get; } = new();
    public int SaveCount { get; private set; }

    public Task AddAsync(Server server, CancellationToken ct) { Servers.Add(server); return Task.CompletedTask; }
    public Task<Server?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Servers.FirstOrDefault(s => s.Id == id));
    public Task<Server?> GetByAgentIdAsync(Guid agentId, CancellationToken ct) => Task.FromResult(Servers.FirstOrDefault(s => s.Agent?.Id == agentId));
    public Task<IReadOnlyList<Server>> ListAsync(Guid? environmentId, int skip, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Server>>(Servers.Where(s => environmentId is null || s.EnvironmentId == environmentId).Skip(skip).Take(take).ToList());
    public Task<int> CountAsync(Guid? environmentId, CancellationToken ct) => Task.FromResult(Servers.Count(s => environmentId is null || s.EnvironmentId == environmentId));
    public Task AddMetricAsync(ServerMetricSample sample, CancellationToken ct) { Metrics.Add(sample); return Task.CompletedTask; }
    public Task<IReadOnlyList<ServerMetricSample>> GetRecentMetricsAsync(Guid serverId, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ServerMetricSample>>(Metrics.Where(m => m.ServerId == serverId).OrderByDescending(m => m.CollectedAt).Take(take).ToList());
    public Task SaveChangesAsync(CancellationToken ct) { SaveCount++; return Task.CompletedTask; }
}

internal sealed class InMemoryAuditLog : IAuditLog
{
    public List<AuditEntry> Entries { get; } = new();

    public Task RecordAsync(AuditRecord record, CancellationToken ct)
    {
        Entries.Add(AuditEntry.Create(Entries.LastOrDefault(), record.Actor, record.Origin, record.Action, record.Target, record.Result, record.Details, record.At));
        return Task.CompletedTask;
    }
}

internal sealed class InMemoryDockerRepository : Bonomi.BIM.Application.Docker.IDockerRepository
{
    public List<Bonomi.BIM.Domain.Docker.DockerContainer> Containers { get; } = new();

    public Task<IReadOnlyList<Bonomi.BIM.Domain.Docker.DockerContainer>> ListAsync(Guid? serverId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Docker.DockerContainer>>(
            Containers.Where(c => serverId is null || c.ServerId == serverId).OrderBy(c => c.Name).ToList());
    public Task<Bonomi.BIM.Domain.Docker.DockerContainer?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Containers.FirstOrDefault(c => c.Id == id));
    public Task AddRangeAsync(IEnumerable<Bonomi.BIM.Domain.Docker.DockerContainer> containers, CancellationToken ct) { Containers.AddRange(containers); return Task.CompletedTask; }
    public void RemoveRange(IEnumerable<Bonomi.BIM.Domain.Docker.DockerContainer> containers) { foreach (var c in containers.ToList()) Containers.Remove(c); }
}

internal sealed class InMemoryAgentCommandRepository : Bonomi.BIM.Application.Agents.IAgentCommandRepository
{
    public List<Bonomi.BIM.Domain.Agents.AgentCommand> Commands { get; } = new();

    public Task AddAsync(Bonomi.BIM.Domain.Agents.AgentCommand command, CancellationToken ct) { Commands.Add(command); return Task.CompletedTask; }
    public Task<Bonomi.BIM.Domain.Agents.AgentCommand?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Commands.FirstOrDefault(c => c.Id == id));
    public Task<Bonomi.BIM.Domain.Agents.AgentCommand?> FindByIdempotencyKeyAsync(Guid agentId, string key, CancellationToken ct)
        => Task.FromResult(Commands.FirstOrDefault(c => c.AgentId == agentId && c.IdempotencyKey == key));
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Agents.AgentCommand>> ListPendingAsync(Guid agentId, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Agents.AgentCommand>>(Commands
            .Where(c => c.AgentId == agentId && c.Status == Bonomi.BIM.Domain.Agents.AgentCommandStatus.Pending)
            .OrderByDescending(c => c.Priority).ThenBy(c => c.CreatedAt).Take(take).ToList());
    public Task<int> CountPendingAsync(Guid agentId, DateTimeOffset now, CancellationToken ct)
        => Task.FromResult(Commands.Count(c => c.AgentId == agentId && c.Status == Bonomi.BIM.Domain.Agents.AgentCommandStatus.Pending && !c.IsExpired(now)));
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Agents.AgentCommand>> ListRecentAsync(Guid? agentId, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Agents.AgentCommand>>(Commands
            .Where(c => agentId is null || c.AgentId == agentId).OrderByDescending(c => c.CreatedAt).Take(take).ToList());
}

internal sealed class RecordingNotifier : Bonomi.BIM.Application.Abstractions.IRealtimeNotifier
{
    public List<string> Events { get; } = new();
    public List<Bonomi.BIM.Contracts.Docker.OperationDto> Operations { get; } = new();

    public Task ServerChangedAsync(Bonomi.BIM.Contracts.Servers.ServerDto server, CancellationToken ct) { Events.Add($"server:{server.Id}"); return Task.CompletedTask; }
    public Task ContainersChangedAsync(Guid serverId, CancellationToken ct) { Events.Add($"containers:{serverId}"); return Task.CompletedTask; }
    public Task DatabasesChangedAsync(Guid serverId, CancellationToken ct) { Events.Add($"databases:{serverId}"); return Task.CompletedTask; }
    public Task BackupRecordedAsync(Bonomi.BIM.Contracts.Databases.BackupDto backup, CancellationToken ct) { Events.Add($"backup:{backup.Status}"); return Task.CompletedTask; }
    public Task SyncChangedAsync(Guid groupId, CancellationToken ct) { Events.Add($"sync:{groupId}"); return Task.CompletedTask; }
    public Task FailoverChangedAsync(Guid id, CancellationToken ct) { Events.Add($"failover:{id}"); return Task.CompletedTask; }
    public Task OperationChangedAsync(Bonomi.BIM.Contracts.Docker.OperationDto operation, CancellationToken ct)
    {
        Events.Add($"operation:{operation.Status}");
        Operations.Add(operation);
        return Task.CompletedTask;
    }
}

internal sealed class InMemoryDatabaseRepository : Bonomi.BIM.Application.Databases.IDatabaseRepository
{
    public List<Bonomi.BIM.Domain.Databases.SqlDatabase> Databases { get; } = new();
    public List<Bonomi.BIM.Domain.Replication.BackupRecord> Backups { get; } = new();

    public Task<IReadOnlyList<Bonomi.BIM.Domain.Databases.SqlDatabase>> ListAsync(Guid? serverId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Databases.SqlDatabase>>(Databases.Where(d => serverId is null || d.ServerId == serverId).OrderBy(d => d.Name).ToList());
    public Task<Bonomi.BIM.Domain.Databases.SqlDatabase?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Databases.FirstOrDefault(d => d.Id == id));
    public Task AddRangeAsync(IEnumerable<Bonomi.BIM.Domain.Databases.SqlDatabase> databases, CancellationToken ct) { Databases.AddRange(databases); return Task.CompletedTask; }
    public void RemoveRange(IEnumerable<Bonomi.BIM.Domain.Databases.SqlDatabase> databases) { foreach (var d in databases.ToList()) Databases.Remove(d); }
    public Task AddBackupAsync(Bonomi.BIM.Domain.Replication.BackupRecord backup, CancellationToken ct) { Backups.Add(backup); return Task.CompletedTask; }
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Replication.BackupRecord>> ListBackupsAsync(Guid databaseId, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Replication.BackupRecord>>(Backups.Where(b => b.DatabaseId == databaseId).OrderByDescending(b => b.RecordedAt).ThenByDescending(b => b.FinishedAt).Take(take).ToList());
    public Task<bool> BackupExistsAsync(Guid databaseId, Guid backupSetUuid, CancellationToken ct)
        => Task.FromResult(Backups.Any(b => b.DatabaseId == databaseId && b.BackupSetUuid == backupSetUuid));
}

internal sealed class InMemorySyncRepository : Bonomi.BIM.Application.Sync.ISyncRepository
{
    public List<Bonomi.BIM.Domain.Replication.ReplicationGroup> Groups { get; } = new();
    public List<Bonomi.BIM.Domain.Replication.ReplicaState> States { get; } = new();
    public List<Bonomi.BIM.Domain.Failover.QuorumVoteRecord> Votes { get; } = new();
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Failover.QuorumVoteRecord>> ListVotesAsync(Guid groupId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Failover.QuorumVoteRecord>>(Votes.Where(v => v.GroupId == groupId).ToList());
    public Task AddVoteAsync(Bonomi.BIM.Domain.Failover.QuorumVoteRecord vote, CancellationToken ct) { Votes.Add(vote); return Task.CompletedTask; }
    public List<Bonomi.BIM.Domain.Replication.ReplicationOperation> Operations { get; } = new();

    public Task AddGroupAsync(Bonomi.BIM.Domain.Replication.ReplicationGroup group, CancellationToken ct) { Groups.Add(group); return Task.CompletedTask; }
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Replication.ReplicationGroup>> ListGroupsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Replication.ReplicationGroup>>(Groups.ToList());
    public Task<Bonomi.BIM.Domain.Replication.ReplicationGroup?> GetGroupAsync(Guid id, CancellationToken ct) => Task.FromResult(Groups.FirstOrDefault(g => g.Id == id));
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Replication.ReplicaState>> ListStatesAsync(Guid groupId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Replication.ReplicaState>>(States.Where(s => s.GroupId == groupId).ToList());
    public Task AddStateAsync(Bonomi.BIM.Domain.Replication.ReplicaState state, CancellationToken ct) { States.Add(state); return Task.CompletedTask; }
    public Task<bool> OperationExistsAsync(Guid memberId, string idempotencyKey, CancellationToken ct)
        => Task.FromResult(Operations.Any(o => o.MemberId == memberId && o.IdempotencyKey == idempotencyKey));
    public Task AddOperationAsync(Bonomi.BIM.Domain.Replication.ReplicationOperation operation, CancellationToken ct) { Operations.Add(operation); return Task.CompletedTask; }
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Replication.ReplicationOperation>> ListOperationsAsync(Guid groupId, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Replication.ReplicationOperation>>(
            Operations.Where(o => o.GroupId == groupId).OrderByDescending(o => o.OccurredAt).Take(take).ToList());
}

internal sealed class InMemoryFailoverRepository : Bonomi.BIM.Application.Failover.IFailoverRepository
{
    public List<Bonomi.BIM.Domain.Failover.FailoverExecution> Operations { get; } = new();
    public Task AddAsync(Bonomi.BIM.Domain.Failover.FailoverExecution operation, CancellationToken ct) { Operations.Add(operation); return Task.CompletedTask; }
    public Task<Bonomi.BIM.Domain.Failover.FailoverExecution?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Operations.FirstOrDefault(o => o.Id == id));
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Failover.FailoverExecution>> ListAsync(Guid? groupId, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Failover.FailoverExecution>>(Operations.Where(o => groupId is null || o.ReplicationGroupId == groupId).OrderByDescending(o => o.RequestedAt).Take(take).ToList());
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Failover.FailoverExecution>> ListByStatusAsync(Bonomi.BIM.Domain.Failover.FailoverExecutionStatus status, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Failover.FailoverExecution>>(Operations.Where(o => o.Status == status).ToList());
    public Task<bool> HasActiveAsync(Guid groupId, CancellationToken ct) => Task.FromResult(Operations.Any(o => o.ReplicationGroupId == groupId && o.IsActive));
}
