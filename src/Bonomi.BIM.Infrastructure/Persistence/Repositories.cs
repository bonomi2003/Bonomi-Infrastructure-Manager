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
        => environmentId is null ? db.Servers.Where(s => s.RemovedAt == null)
            : db.Servers.Where(s => s.RemovedAt == null && s.EnvironmentId == environmentId);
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

/// <summary>Uso do servidor que impede a remoção: membro de grupo de sincronização ou testemunha de failover.</summary>
internal sealed class ServerUsage(BimDbContext db) : IServerUsage
{
    public async Task<string?> FindUsageAsync(Guid serverId, CancellationToken ct)
    {
        foreach (var g in await db.ReplicationGroups.AsNoTracking().Where(g => g.RemovedAt == null).ToListAsync(ct))
        {
            if (g.Members.Any(m => m.ServerId == serverId)) return $"grupo de sincronização {g.Name}";
            if (g.WitnessServerIds.Contains(serverId)) return $"testemunha do failover do grupo {g.Name}";
        }
        return null;
    }
}

internal sealed class DockerRepository(BimDbContext db) : IDockerRepository
{
    public async Task<IReadOnlyList<DockerContainer>> ListAsync(Guid? serverId, CancellationToken ct)
        => await (serverId is null ? db.DockerContainers : db.DockerContainers.Where(c => c.ServerId == serverId))
            .Where(c => db.Servers.Any(s => s.Id == c.ServerId && s.RemovedAt == null))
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

    public async Task<IReadOnlyList<AgentCommand>> ListByTypeAsync(Guid agentId, AgentCommandType type, string target, int take, CancellationToken ct)
        => await db.AgentCommands.Where(c => c.AgentId == agentId && c.CommandType == type && c.Target == target)
            .OrderByDescending(c => c.CreatedAt).Take(take).ToListAsync(ct);
}

internal sealed class DatabaseRepository(BimDbContext db) : IDatabaseRepository
{
    public async Task<IReadOnlyList<SqlDatabase>> ListAsync(Guid? serverId, CancellationToken ct)
        => await (serverId is null ? db.SqlDatabases : db.SqlDatabases.Where(d => d.ServerId == serverId))
            .Where(d => db.Servers.Any(s => s.Id == d.ServerId && s.RemovedAt == null)).OrderBy(d => d.Name).ToListAsync(ct);

    public Task<SqlDatabase?> GetAsync(Guid id, CancellationToken ct) => db.SqlDatabases.FirstOrDefaultAsync(d => d.Id == id, ct);

    public Task AddRangeAsync(IEnumerable<SqlDatabase> databases, CancellationToken ct) => db.SqlDatabases.AddRangeAsync(databases, ct);

    public void RemoveRange(IEnumerable<SqlDatabase> databases) => db.SqlDatabases.RemoveRange(databases);

    public async Task AddBackupAsync(BackupRecord backup, CancellationToken ct) => await db.BackupFiles.AddAsync(backup, ct);

    public async Task<IReadOnlyList<BackupRecord>> ListBackupsAsync(Guid databaseId, int take, CancellationToken ct)
        => await db.BackupFiles.Where(b => b.DatabaseId == databaseId)
            .OrderByDescending(b => b.RecordedAt).ThenByDescending(b => b.FinishedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<BackupRecord>> ListBackupsBetweenAsync(Guid databaseId, DateTimeOffset from, DateTimeOffset to,
        IReadOnlyCollection<BackupType>? types, CancellationToken ct)
    {
        var q = db.BackupFiles.Where(b => b.DatabaseId == databaseId && b.FinishedAt >= from && b.FinishedAt <= to);
        if (types is not null) q = q.Where(b => types.Contains(b.BackupType));
        return await q.OrderBy(b => b.FinishedAt).ToListAsync(ct);
    }

    public Task<bool> BackupExistsAsync(Guid databaseId, Guid backupSetUuid, CancellationToken ct)
        => db.BackupFiles.AnyAsync(b => b.DatabaseId == databaseId && b.BackupSetUuid == backupSetUuid, ct);

    public async Task<IReadOnlyList<BackupPolicySettings>> ListPoliciesAsync(Guid? serverId, CancellationToken ct)
        => await (serverId is null ? db.BackupPolicies : db.BackupPolicies.Where(p => p.ServerId == serverId)).ToListAsync(ct);

    public async Task AddPolicyAsync(BackupPolicySettings policy, CancellationToken ct) => await db.BackupPolicies.AddAsync(policy, ct);
}

internal sealed class SyncRepository(BimDbContext db) : ISyncRepository
{
    public async Task AddGroupAsync(ReplicationGroup group, CancellationToken ct) => await db.ReplicationGroups.AddAsync(group, ct);

    public async Task<IReadOnlyList<ReplicationGroup>> ListGroupsAsync(CancellationToken ct)
        => await db.ReplicationGroups.Where(g => g.RemovedAt == null).OrderBy(g => g.Name).ToListAsync(ct);

    public Task<ReplicationGroup?> GetGroupAsync(Guid id, CancellationToken ct) => db.ReplicationGroups.FirstOrDefaultAsync(g => g.Id == id && g.RemovedAt == null, ct);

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

    public async Task<IReadOnlyList<SqlRouteState>> ListRouteStatesAsync(Guid groupId, CancellationToken ct)
        => await db.SqlRouteStates.Where(s => s.GroupId == groupId).ToListAsync(ct);

    public async Task AddRouteStateAsync(SqlRouteState state, CancellationToken ct) => await db.SqlRouteStates.AddAsync(state, ct);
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

    public async Task AddRehearsalAsync(FailoverRehearsalRecord rehearsal, CancellationToken ct) => await db.FailoverRehearsals.AddAsync(rehearsal, ct);

    public async Task<IReadOnlyList<FailoverRehearsalRecord>> ListRehearsalsAsync(Guid? groupId, int take, CancellationToken ct)
        => await db.FailoverRehearsals.AsNoTracking().Where(r => groupId == null || r.ReplicationGroupId == groupId)
            .OrderByDescending(r => r.At).Take(take).ToListAsync(ct);
}

internal sealed class ApplicationRepository(BimDbContext db) : Bonomi.BIM.Application.Monitoring.IApplicationRepository
{
    public async Task AddAsync(Bonomi.BIM.Domain.Applications.MonitoredApplication app, CancellationToken ct) => await db.Applications.AddAsync(app, ct);
    public Task<Bonomi.BIM.Domain.Applications.MonitoredApplication?> GetAsync(Guid id, CancellationToken ct) => db.Applications.FirstOrDefaultAsync(a => a.Id == id, ct);
    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Applications.MonitoredApplication>> ListAsync(CancellationToken ct) => await db.Applications.ToListAsync(ct);
    public void Remove(Bonomi.BIM.Domain.Applications.MonitoredApplication app) => db.Applications.Remove(app);

    public async Task AddResultAsync(Bonomi.BIM.Application.Monitoring.StoredHealthCheck r, CancellationToken ct)
        => await db.HealthChecks.AddAsync(new HealthCheckRow
        {
            Id = r.Id, ApplicationId = r.ApplicationId, EndpointId = r.EndpointId, At = r.Result.At, Up = r.Result.Up, StatusCode = r.Result.StatusCode,
            DurationMs = r.Result.DurationMs, Error = r.Result.Error is { Length: > 1000 } e ? e[..1000] : r.Result.Error,
            CertificateExpiresAt = r.Result.CertificateExpiresAt,
        }, ct);

    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Applications.HealthCheckResult>> ListResultsAsync(Guid endpointId, DateTimeOffset since, int take, CancellationToken ct)
    {
        var rows = await db.HealthChecks.AsNoTracking().Where(h => h.EndpointId == endpointId && h.At >= since)
            .OrderByDescending(h => h.At).Take(take).ToListAsync(ct);
        return rows.OrderBy(h => h.At).Select(h => h.ToResult()).ToList();
    }

    public async Task<int> DeleteResultsBeforeAsync(DateTimeOffset before, CancellationToken ct)
    {
        if (db.Database.IsRelational()) return await db.HealthChecks.Where(h => h.At < before).ExecuteDeleteAsync(ct);
        var old = await db.HealthChecks.Where(h => h.At < before).ToListAsync(ct);
        db.HealthChecks.RemoveRange(old);
        await db.SaveChangesAsync(ct);
        return old.Count;
    }

    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}

internal sealed class AlertRepository(BimDbContext db) : Bonomi.BIM.Application.Monitoring.IAlertRepository
{
    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.AlertRule>> ListRulesAsync(CancellationToken ct) => await db.AlertRules.ToListAsync(ct);
    public async Task AddRuleAsync(Bonomi.BIM.Domain.Alerts.AlertRule rule, CancellationToken ct) => await db.AlertRules.AddAsync(rule, ct);
    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.AlertState>> ListStatesAsync(CancellationToken ct) => await db.AlertStates.ToListAsync(ct);
    public async Task AddStateAsync(Bonomi.BIM.Domain.Alerts.AlertState state, CancellationToken ct) => await db.AlertStates.AddAsync(state, ct);

    public async Task<Bonomi.BIM.Domain.Alerts.Incident?> GetOpenIncidentAsync(string rootResource, CancellationToken ct)
        => db.ChangeTracker.Entries<Bonomi.BIM.Domain.Alerts.Incident>().Select(e => e.Entity).FirstOrDefault(i => i.IsOpen && i.RootResource == rootResource)
           ?? await db.Incidents.FirstOrDefaultAsync(i => i.RootResource == rootResource && i.Status != Bonomi.BIM.Domain.Alerts.IncidentStatus.Resolved, ct);

    public Task<Bonomi.BIM.Domain.Alerts.Incident?> GetIncidentAsync(Guid id, CancellationToken ct) => db.Incidents.FirstOrDefaultAsync(i => i.Id == id, ct);

    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.Incident>> ListIncidentsAsync(bool? open, DateTimeOffset? since, int take, CancellationToken ct)
    {
        var q = db.Incidents.AsQueryable();
        if (open == true) q = q.Where(i => i.Status != Bonomi.BIM.Domain.Alerts.IncidentStatus.Resolved);
        if (open == false) q = q.Where(i => i.Status == Bonomi.BIM.Domain.Alerts.IncidentStatus.Resolved);
        if (since is { } s) q = q.Where(i => i.OpenedAt >= s);
        return await q.OrderByDescending(i => i.OpenedAt).Take(take).ToListAsync(ct);
    }

    public async Task AddIncidentAsync(Bonomi.BIM.Domain.Alerts.Incident incident, CancellationToken ct)
    {
        var tracked = db.ChangeTracker.Entries<Bonomi.BIM.Domain.Alerts.Incident>().Select(e => e.Entity.Number).DefaultIfEmpty(0).Max();
        var stored = await db.Incidents.Select(i => (long?)i.Number).MaxAsync(ct) ?? 0;
        incident.AssignNumber(Math.Max(tracked, stored) + 1);
        await db.Incidents.AddAsync(incident, ct);
    }

    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.NotificationChannel>> ListChannelsAsync(CancellationToken ct) => await db.NotificationChannels.ToListAsync(ct);
    public async Task AddChannelAsync(Bonomi.BIM.Domain.Alerts.NotificationChannel channel, CancellationToken ct) => await db.NotificationChannels.AddAsync(channel, ct);
    public async Task AddDeliveryAsync(Bonomi.BIM.Domain.Alerts.NotificationDelivery delivery, CancellationToken ct) => await db.NotificationDeliveries.AddAsync(delivery, ct);

    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.NotificationDelivery>> ListDueDeliveriesAsync(DateTimeOffset now, int take, CancellationToken ct)
        => await db.NotificationDeliveries.Where(d => d.Status == Bonomi.BIM.Domain.Alerts.DeliveryStatus.Pending && d.NextAttemptAt <= now)
            .OrderBy(d => d.CreatedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.NotificationDelivery>> ListDeliveriesAsync(int take, CancellationToken ct)
        => await db.NotificationDeliveries.AsNoTracking().OrderByDescending(d => d.CreatedAt).Take(take).ToListAsync(ct);

    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}


/// <summary>Retenção (SDD §18.2). ExecuteDelete no PostgreSQL; RemoveRange no provedor em memória dos testes.</summary>
internal sealed class RetentionRepository(BimDbContext db) : Bonomi.BIM.Application.Retention.IRetentionRepository
{
    public async Task<DateTimeOffset?> GetLatestRollupHourAsync(CancellationToken ct)
        => await db.ServerMetricsHourly.AnyAsync(ct) ? await db.ServerMetricsHourly.MaxAsync(r => r.Hour, ct) : null;

    public async Task<DateTimeOffset?> GetOldestSampleAsync(CancellationToken ct)
        => await db.ServerMetrics.AnyAsync(ct) ? await db.ServerMetrics.MinAsync(s => s.CollectedAt, ct) : null;

    public async Task<IReadOnlyList<ServerMetricSample>> ListSamplesAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        => await db.ServerMetrics.AsNoTracking().Where(s => s.CollectedAt >= from && s.CollectedAt < to).ToListAsync(ct);

    public async Task UpsertRollupsAsync(IReadOnlyList<ServerMetricHourly> rollups, CancellationToken ct)
    {
        if (rollups.Count == 0) return;
        var min = rollups.Min(r => r.Hour);
        var max = rollups.Max(r => r.Hour);
        var servers = rollups.Select(r => r.ServerId).Distinct().ToList();
        await DeleteAsync(db.ServerMetricsHourly.Where(r => r.Hour >= min && r.Hour <= max && servers.Contains(r.ServerId)), ct);
        db.ServerMetricsHourly.AddRange(rollups);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    public Task<int> DeleteSamplesBeforeAsync(DateTimeOffset before, CancellationToken ct)
        => DeleteAsync(db.ServerMetrics.Where(s => s.CollectedAt < before), ct);

    public Task<int> DeleteRollupsBeforeAsync(DateTimeOffset before, CancellationToken ct)
        => DeleteAsync(db.ServerMetricsHourly.Where(r => r.Hour < before), ct);

    public async Task<int> DeleteOperationsBeforeAsync(DateTimeOffset before, CancellationToken ct)
        => await DeleteAsync(db.AgentCommands.Where(c => c.FinishedAt != null && c.FinishedAt < before), ct)
           + await DeleteAsync(db.ReplicationOperations.Where(o => o.OccurredAt < before), ct)
           + await DeleteAsync(db.NotificationDeliveries.Where(d => d.Status != Bonomi.BIM.Domain.Alerts.DeliveryStatus.Pending && d.CreatedAt < before), ct);

    private async Task<int> DeleteAsync<T>(IQueryable<T> query, CancellationToken ct) where T : class
    {
        if (db.Database.IsRelational()) return await query.ExecuteDeleteAsync(ct);
        var items = await query.ToListAsync(ct);
        db.RemoveRange(items);
        await db.SaveChangesAsync(ct);
        return items.Count;
    }
}

internal sealed class EnvironmentRepository(BimDbContext db) : Bonomi.BIM.Application.Environments.IEnvironmentRepository
{
    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Environments.Project>> ListProjectsAsync(CancellationToken ct) => await db.Projects.ToListAsync(ct);
    public Task<Bonomi.BIM.Domain.Environments.Project?> GetProjectAsync(Guid id, CancellationToken ct) => db.Projects.FirstOrDefaultAsync(p => p.Id == id, ct);
    public async Task AddProjectAsync(Bonomi.BIM.Domain.Environments.Project project, CancellationToken ct) => await db.Projects.AddAsync(project, ct);
    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Environments.ProjectEnvironment>> ListEnvironmentsAsync(CancellationToken ct) => await db.Environments.ToListAsync(ct);
    public Task<Bonomi.BIM.Domain.Environments.ProjectEnvironment?> GetEnvironmentAsync(Guid id, CancellationToken ct) => db.Environments.FirstOrDefaultAsync(e => e.Id == id, ct);
    public async Task AddEnvironmentAsync(Bonomi.BIM.Domain.Environments.ProjectEnvironment environment, CancellationToken ct) => await db.Environments.AddAsync(environment, ct);
    public Task RemoveEnvironmentAsync(Bonomi.BIM.Domain.Environments.ProjectEnvironment environment, CancellationToken ct) { db.Environments.Remove(environment); return Task.CompletedTask; }

    public async Task<IReadOnlyDictionary<Guid, (int Servers, int Applications)>> CountUsageAsync(CancellationToken ct)
    {
        var servers = await db.Servers.GroupBy(s => s.EnvironmentId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var apps = await db.Applications.GroupBy(a => a.EnvironmentId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        return servers.Select(x => x.Key).Union(apps.Select(x => x.Key)).ToDictionary(k => k,
            k => (servers.FirstOrDefault(x => x.Key == k)?.Count ?? 0, apps.FirstOrDefault(x => x.Key == k)?.Count ?? 0));
    }

    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}

internal sealed class AcronisRepository(BimDbContext db) : Bonomi.BIM.Application.Acronis.IAcronisRepository
{
    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Acronis.AcronisIntegration>> ListIntegrationsAsync(CancellationToken ct)
    {
        var stored = await db.AcronisIntegrations.ToListAsync(ct);
        return stored.Concat(db.AcronisIntegrations.Local.Where(i => db.Entry(i).State == EntityState.Added))
            .Where(i => db.Entry(i).State != EntityState.Deleted).Distinct().ToList();
    }
    public async Task AddIntegrationAsync(Bonomi.BIM.Domain.Acronis.AcronisIntegration integration, CancellationToken ct)
        => await db.AcronisIntegrations.AddAsync(integration, ct);
    public Task RemoveIntegrationAsync(Bonomi.BIM.Domain.Acronis.AcronisIntegration integration, CancellationToken ct)
    { db.AcronisIntegrations.Remove(integration); return Task.CompletedTask; }
    public async Task<IReadOnlyList<Bonomi.BIM.Domain.Acronis.AcronisWorkload>> ListWorkloadsAsync(CancellationToken ct)
    {
        var stored = await db.AcronisWorkloads.ToListAsync(ct);
        return stored.Concat(db.AcronisWorkloads.Local.Where(w => db.Entry(w).State == EntityState.Added))
            .Where(w => db.Entry(w).State != EntityState.Deleted).Distinct().ToList();
    }
    public async Task AddWorkloadAsync(Bonomi.BIM.Domain.Acronis.AcronisWorkload workload, CancellationToken ct) => await db.AcronisWorkloads.AddAsync(workload, ct);
    public Task RemoveWorkloadAsync(Bonomi.BIM.Domain.Acronis.AcronisWorkload workload, CancellationToken ct)
    { db.AcronisWorkloads.Remove(workload); return Task.CompletedTask; }
    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
