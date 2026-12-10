using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Agents;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Docker;
using Bonomi.BIM.Application.Sync;
using Bonomi.BIM.Domain.Databases;
using Bonomi.BIM.Domain.Replication;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Audit;
using Bonomi.BIM.Domain.Docker;
using Bonomi.BIM.Domain.Servers;
using Microsoft.EntityFrameworkCore;

namespace Bonomi.BIM.Infrastructure.Persistence;

internal sealed class ServerRepository(BimDbContext db) : IServerRepository
{
    public async Task AddAsync(Server server, CancellationToken ct) => await db.Servers.AddAsync(server, ct);

    public Task<Server?> GetAsync(Guid id, CancellationToken ct) => db.Servers.FirstOrDefaultAsync(s => s.Id == id, ct);

    public Task<Server?> GetByAgentIdAsync(Guid agentId, CancellationToken ct)
        => db.Servers.FirstOrDefaultAsync(s => s.Agent != null && s.Agent.Id == agentId, ct);

    public async Task<IReadOnlyList<Server>> ListAsync(Guid? environmentId, int skip, int take, CancellationToken ct)
        => await Filter(environmentId).OrderBy(s => s.Name).Skip(skip).Take(take).ToListAsync(ct);

    public Task<int> CountAsync(Guid? environmentId, CancellationToken ct) => Filter(environmentId).CountAsync(ct);

    public async Task AddMetricAsync(ServerMetricSample sample, CancellationToken ct) => await db.ServerMetrics.AddAsync(sample, ct);

    public async Task<IReadOnlyList<ServerMetricSample>> GetRecentMetricsAsync(Guid serverId, int take, CancellationToken ct)
        => await db.ServerMetrics.Where(m => m.ServerId == serverId).OrderByDescending(m => m.CollectedAt).Take(take).ToListAsync(ct);

    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    private IQueryable<Server> Filter(Guid? environmentId)
        => environmentId is null ? db.Servers : db.Servers.Where(s => s.EnvironmentId == environmentId);
}

/// <summary>Auditoria encadeada por hash. Persistida junto com a unidade de trabalho do caso de uso.</summary>
internal sealed class AuditLog(BimDbContext db) : IAuditLog
{
    public async Task RecordAsync(AuditRecord r, CancellationToken ct)
    {
        var previous = db.AuditLogs.Local.OrderByDescending(a => a.Sequence).FirstOrDefault()
                       ?? await db.AuditLogs.OrderByDescending(a => a.Sequence).FirstOrDefaultAsync(ct);
        var entry = AuditEntry.Create(previous, r.Actor, r.Origin, r.Action, r.Target, r.Result, r.Details, r.At);
        await db.AuditLogs.AddAsync(entry, ct);
    }
}

internal sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

internal sealed class DockerRepository(BimDbContext db) : IDockerRepository
{
    public async Task<IReadOnlyList<DockerContainer>> ListAsync(Guid? serverId, CancellationToken ct)
        => await (serverId is null ? db.DockerContainers : db.DockerContainers.Where(c => c.ServerId == serverId))
            .OrderBy(c => c.Name).ToListAsync(ct);

    public Task<DockerContainer?> GetAsync(Guid id, CancellationToken ct) => db.DockerContainers.FirstOrDefaultAsync(c => c.Id == id, ct);

    public Task AddRangeAsync(IEnumerable<DockerContainer> containers, CancellationToken ct) => db.DockerContainers.AddRangeAsync(containers, ct);

    public void RemoveRange(IEnumerable<DockerContainer> containers) => db.DockerContainers.RemoveRange(containers);
}

internal sealed class AgentCommandRepository(BimDbContext db) : IAgentCommandRepository
{
    public async Task AddAsync(AgentCommand command, CancellationToken ct) => await db.AgentCommands.AddAsync(command, ct);

    public Task<AgentCommand?> GetAsync(Guid id, CancellationToken ct) => db.AgentCommands.FirstOrDefaultAsync(c => c.Id == id, ct);

    public Task<AgentCommand?> FindByIdempotencyKeyAsync(Guid agentId, string key, CancellationToken ct)
        => db.AgentCommands.FirstOrDefaultAsync(c => c.AgentId == agentId && c.IdempotencyKey == key, ct);

    public async Task<IReadOnlyList<AgentCommand>> ListPendingAsync(Guid agentId, int take, CancellationToken ct)
        => await db.AgentCommands.Where(c => c.AgentId == agentId && c.Status == AgentCommandStatus.Pending)
            .OrderByDescending(c => c.Priority).ThenBy(c => c.CreatedAt).Take(take).ToListAsync(ct);

    public Task<int> CountPendingAsync(Guid agentId, DateTimeOffset now, CancellationToken ct)
        => db.AgentCommands.CountAsync(c => c.AgentId == agentId && c.Status == AgentCommandStatus.Pending && c.ExpiresAt >= now, ct);

    public async Task<IReadOnlyList<AgentCommand>> ListRecentAsync(Guid? agentId, int take, CancellationToken ct)
        => await (agentId is null ? db.AgentCommands : db.AgentCommands.Where(c => c.AgentId == agentId))
            .OrderByDescending(c => c.CreatedAt).Take(take).ToListAsync(ct);
}

internal sealed class DatabaseRepository(BimDbContext db) : IDatabaseRepository
{
    public async Task<IReadOnlyList<SqlDatabase>> ListAsync(Guid? serverId, CancellationToken ct)
        => await (serverId is null ? db.SqlDatabases : db.SqlDatabases.Where(d => d.ServerId == serverId)).OrderBy(d => d.Name).ToListAsync(ct);

    public Task<SqlDatabase?> GetAsync(Guid id, CancellationToken ct) => db.SqlDatabases.FirstOrDefaultAsync(d => d.Id == id, ct);

    public Task AddRangeAsync(IEnumerable<SqlDatabase> databases, CancellationToken ct) => db.SqlDatabases.AddRangeAsync(databases, ct);

    public void RemoveRange(IEnumerable<SqlDatabase> databases) => db.SqlDatabases.RemoveRange(databases);

    public async Task AddBackupAsync(BackupRecord backup, CancellationToken ct) => await db.BackupFiles.AddAsync(backup, ct);

    public async Task<IReadOnlyList<BackupRecord>> ListBackupsAsync(Guid databaseId, int take, CancellationToken ct)
        => await db.BackupFiles.Where(b => b.DatabaseId == databaseId)
            .OrderByDescending(b => b.RecordedAt).ThenByDescending(b => b.FinishedAt).Take(take).ToListAsync(ct);

    public Task<bool> BackupExistsAsync(Guid databaseId, Guid backupSetUuid, CancellationToken ct)
        => db.BackupFiles.AnyAsync(b => b.DatabaseId == databaseId && b.BackupSetUuid == backupSetUuid, ct);
}

internal sealed class SyncRepository(BimDbContext db) : ISyncRepository
{
    public async Task AddGroupAsync(ReplicationGroup group, CancellationToken ct) => await db.ReplicationGroups.AddAsync(group, ct);

    public async Task<IReadOnlyList<ReplicationGroup>> ListGroupsAsync(CancellationToken ct)
        => await db.ReplicationGroups.OrderBy(g => g.Name).ToListAsync(ct);

    public Task<ReplicationGroup?> GetGroupAsync(Guid id, CancellationToken ct) => db.ReplicationGroups.FirstOrDefaultAsync(g => g.Id == id, ct);

    public async Task<IReadOnlyList<ReplicaState>> ListStatesAsync(Guid groupId, CancellationToken ct)
    {
        var saved = await db.ReplicaStates.Where(s => s.GroupId == groupId).ToListAsync(ct);
        // Inclui os recém-adicionados ainda não salvos, para o mesmo relatório enxergar o próprio estado.
        var pending = db.ChangeTracker.Entries<ReplicaState>().Where(e => e.State == EntityState.Added && e.Entity.GroupId == groupId).Select(e => e.Entity);
        return saved.Union(pending).ToList();
    }

    public async Task AddStateAsync(ReplicaState state, CancellationToken ct) => await db.ReplicaStates.AddAsync(state, ct);

    public async Task<bool> OperationExistsAsync(Guid memberId, string idempotencyKey, CancellationToken ct)
        => db.ChangeTracker.Entries<ReplicationOperation>().Any(e => e.State == EntityState.Added && e.Entity.MemberId == memberId && e.Entity.IdempotencyKey == idempotencyKey)
           || await db.ReplicationOperations.AnyAsync(o => o.MemberId == memberId && o.IdempotencyKey == idempotencyKey, ct);

    public async Task AddOperationAsync(ReplicationOperation operation, CancellationToken ct) => await db.ReplicationOperations.AddAsync(operation, ct);

    public async Task<IReadOnlyList<ReplicationOperation>> ListOperationsAsync(Guid groupId, int take, CancellationToken ct)
        => await db.ReplicationOperations.Where(o => o.GroupId == groupId).OrderByDescending(o => o.OccurredAt).ThenByDescending(o => o.RecordedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<QuorumVoteRecord>> ListVotesAsync(Guid groupId, CancellationToken ct)
    {
        var saved = await db.QuorumVotes.Where(v => v.GroupId == groupId).ToListAsync(ct);
        var pending = db.ChangeTracker.Entries<QuorumVoteRecord>().Where(e => e.State == EntityState.Added && e.Entity.GroupId == groupId).Select(e => e.Entity);
        return saved.Union(pending).ToList();
    }

    public async Task AddVoteAsync(QuorumVoteRecord vote, CancellationToken ct) => await db.QuorumVotes.AddAsync(vote, ct);
}

internal sealed class FailoverRepository(BimDbContext db) : Bonomi.BIM.Application.Failover.IFailoverRepository
{
    public async Task AddAsync(FailoverExecution operation, CancellationToken ct) => await db.FailoverOperations.AddAsync(operation, ct);

    public Task<FailoverExecution?> GetAsync(Guid id, CancellationToken ct) => db.FailoverOperations.FirstOrDefaultAsync(o => o.Id == id, ct);

    public async Task<IReadOnlyList<FailoverExecution>> ListAsync(Guid? groupId, int take, CancellationToken ct)
        => await db.FailoverOperations.Where(o => groupId == null || o.ReplicationGroupId == groupId).OrderByDescending(o => o.RequestedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<FailoverExecution>> ListByStatusAsync(FailoverExecutionStatus status, CancellationToken ct)
        => await db.FailoverOperations.Where(o => o.Status == status).ToListAsync(ct);

    public async Task<bool> HasActiveAsync(Guid groupId, CancellationToken ct)
        => db.ChangeTracker.Entries<FailoverExecution>().Any(e => e.State == EntityState.Added && e.Entity.ReplicationGroupId == groupId && e.Entity.IsActive)
           || await db.FailoverOperations.AnyAsync(o => o.ReplicationGroupId == groupId
               && (o.Status == FailoverExecutionStatus.AwaitingApproval || o.Status == FailoverExecutionStatus.Running || o.Status == FailoverExecutionStatus.Blocked), ct);
}
