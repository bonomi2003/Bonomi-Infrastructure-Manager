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
        => Task.FromResult<IReadOnlyList<Server>>(Servers.Where(s => !s.IsRemoved && (environmentId is null || s.EnvironmentId == environmentId)).Skip(skip).Take(take).ToList());
    public Task<int> CountAsync(Guid? environmentId, CancellationToken ct) => Task.FromResult(Servers.Count(s => !s.IsRemoved && (environmentId is null || s.EnvironmentId == environmentId)));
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
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Agents.AgentCommand>> ListByTypeAsync(Guid agentId, Bonomi.BIM.Domain.Agents.AgentCommandType type, string target, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Agents.AgentCommand>>(Commands
            .Where(c => c.AgentId == agentId && c.CommandType == type && c.Target == target).OrderByDescending(c => c.CreatedAt).Take(take).ToList());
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
    public Task ApplicationChangedAsync(Guid id, CancellationToken ct) { Events.Add($"application:{id}"); return Task.CompletedTask; }
    public Task IncidentChangedAsync(Guid id, CancellationToken ct) { Events.Add($"incident:{id}"); return Task.CompletedTask; }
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
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Replication.BackupRecord>> ListBackupsBetweenAsync(Guid databaseId, DateTimeOffset from, DateTimeOffset to,
        IReadOnlyCollection<Bonomi.BIM.Domain.Replication.BackupType>? types, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Replication.BackupRecord>>(Backups.Where(b => b.DatabaseId == databaseId
            && b.FinishedAt >= from && b.FinishedAt <= to && (types is null || types.Contains(b.BackupType))).OrderBy(b => b.FinishedAt).ToList());
    public List<Bonomi.BIM.Domain.Databases.BackupPolicySettings> Policies { get; } = new();
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Databases.BackupPolicySettings>> ListPoliciesAsync(Guid? serverId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Databases.BackupPolicySettings>>(Policies.Where(p => serverId is null || p.ServerId == serverId).ToList());
    public Task AddPolicyAsync(Bonomi.BIM.Domain.Databases.BackupPolicySettings policy, CancellationToken ct) { Policies.Add(policy); return Task.CompletedTask; }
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
    public List<Bonomi.BIM.Domain.Failover.SqlRouteState> RouteStates { get; } = new();
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Failover.SqlRouteState>> ListRouteStatesAsync(Guid groupId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Failover.SqlRouteState>>(RouteStates.Where(s => s.GroupId == groupId).ToList());
    public Task AddRouteStateAsync(Bonomi.BIM.Domain.Failover.SqlRouteState state, CancellationToken ct) { RouteStates.Add(state); return Task.CompletedTask; }

    public Task AddGroupAsync(Bonomi.BIM.Domain.Replication.ReplicationGroup group, CancellationToken ct) { Groups.Add(group); return Task.CompletedTask; }
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Replication.ReplicationGroup>> ListGroupsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Replication.ReplicationGroup>>(Groups.Where(g => !g.IsRemoved).ToList());
    public Task<Bonomi.BIM.Domain.Replication.ReplicationGroup?> GetGroupAsync(Guid id, CancellationToken ct) => Task.FromResult(Groups.FirstOrDefault(g => g.Id == id && !g.IsRemoved));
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
    public List<Bonomi.BIM.Domain.Failover.FailoverRehearsalRecord> Rehearsals { get; } = new();
    public Task AddRehearsalAsync(Bonomi.BIM.Domain.Failover.FailoverRehearsalRecord rehearsal, CancellationToken ct) { Rehearsals.Add(rehearsal); return Task.CompletedTask; }
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Failover.FailoverRehearsalRecord>> ListRehearsalsAsync(Guid? groupId, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Failover.FailoverRehearsalRecord>>(Rehearsals.Where(r => groupId is null || r.ReplicationGroupId == groupId).OrderByDescending(r => r.At).Take(take).ToList());
}

internal sealed class InMemoryApplicationRepository : Bonomi.BIM.Application.Monitoring.IApplicationRepository
{
    public List<Bonomi.BIM.Domain.Applications.MonitoredApplication> Apps { get; } = new();
    public List<Bonomi.BIM.Application.Monitoring.StoredHealthCheck> Results { get; } = new();

    public Task AddAsync(Bonomi.BIM.Domain.Applications.MonitoredApplication app, CancellationToken ct) { Apps.Add(app); return Task.CompletedTask; }
    public Task<Bonomi.BIM.Domain.Applications.MonitoredApplication?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Apps.FirstOrDefault(a => a.Id == id));
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Applications.MonitoredApplication>> ListAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Applications.MonitoredApplication>>(Apps.ToList());
    public void Remove(Bonomi.BIM.Domain.Applications.MonitoredApplication app) => Apps.Remove(app);
    public Task AddResultAsync(Bonomi.BIM.Application.Monitoring.StoredHealthCheck result, CancellationToken ct) { Results.Add(result); return Task.CompletedTask; }
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Applications.HealthCheckResult>> ListResultsAsync(Guid endpointId, DateTimeOffset since, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Applications.HealthCheckResult>>(Results.Where(r => r.EndpointId == endpointId && r.Result.At >= since)
            .OrderByDescending(r => r.Result.At).Take(take).OrderBy(r => r.Result.At).Select(r => r.Result).ToList());
    public Task<int> DeleteResultsBeforeAsync(DateTimeOffset before, CancellationToken ct) => Task.FromResult(Results.RemoveAll(r => r.Result.At < before));
    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
}

internal sealed class InMemoryAlertRepository : Bonomi.BIM.Application.Monitoring.IAlertRepository
{
    public List<Bonomi.BIM.Domain.Alerts.AlertRule> Rules { get; } = new();
    public List<Bonomi.BIM.Domain.Alerts.AlertState> States { get; } = new();
    public List<Bonomi.BIM.Domain.Alerts.Incident> Incidents { get; } = new();
    public List<Bonomi.BIM.Domain.Alerts.NotificationChannel> Channels { get; } = new();
    public List<Bonomi.BIM.Domain.Alerts.NotificationDelivery> Deliveries { get; } = new();

    public Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.AlertRule>> ListRulesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Alerts.AlertRule>>(Rules.ToList());
    public Task AddRuleAsync(Bonomi.BIM.Domain.Alerts.AlertRule rule, CancellationToken ct) { Rules.Add(rule); return Task.CompletedTask; }
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.AlertState>> ListStatesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Alerts.AlertState>>(States.ToList());
    public Task AddStateAsync(Bonomi.BIM.Domain.Alerts.AlertState state, CancellationToken ct) { States.Add(state); return Task.CompletedTask; }
    public Task<Bonomi.BIM.Domain.Alerts.Incident?> GetOpenIncidentAsync(string rootResource, CancellationToken ct)
        => Task.FromResult(Incidents.FirstOrDefault(i => i.IsOpen && i.RootResource == rootResource));
    public Task<Bonomi.BIM.Domain.Alerts.Incident?> GetIncidentAsync(Guid id, CancellationToken ct) => Task.FromResult(Incidents.FirstOrDefault(i => i.Id == id));
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.Incident>> ListIncidentsAsync(bool? open, DateTimeOffset? since, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Alerts.Incident>>(Incidents.Where(i => (open is null || i.IsOpen == open) && (since is null || i.OpenedAt >= since))
            .OrderByDescending(i => i.OpenedAt).Take(take).ToList());
    public Task AddIncidentAsync(Bonomi.BIM.Domain.Alerts.Incident incident, CancellationToken ct)
    {
        incident.AssignNumber(Incidents.Count + 1);
        Incidents.Add(incident);
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.NotificationChannel>> ListChannelsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Alerts.NotificationChannel>>(Channels.ToList());
    public Task AddChannelAsync(Bonomi.BIM.Domain.Alerts.NotificationChannel channel, CancellationToken ct) { Channels.Add(channel); return Task.CompletedTask; }
    public Task AddDeliveryAsync(Bonomi.BIM.Domain.Alerts.NotificationDelivery delivery, CancellationToken ct) { Deliveries.Add(delivery); return Task.CompletedTask; }
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.NotificationDelivery>> ListDueDeliveriesAsync(DateTimeOffset now, int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Alerts.NotificationDelivery>>(Deliveries
            .Where(d => d.Status == Bonomi.BIM.Domain.Alerts.DeliveryStatus.Pending && d.NextAttemptAt <= now).OrderBy(d => d.CreatedAt).Take(take).ToList());
    public Task<IReadOnlyList<Bonomi.BIM.Domain.Alerts.NotificationDelivery>> ListDeliveriesAsync(int take, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Domain.Alerts.NotificationDelivery>>(Deliveries.OrderByDescending(d => d.CreatedAt).Take(take).ToList());
    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
}

internal sealed class FakeSecretProtector : Bonomi.BIM.Application.Monitoring.ISecretProtector
{
    public string Protect(string plain) => "enc:" + plain;
    public string Unprotect(string protectedValue) => protectedValue["enc:".Length..];
}

internal sealed class RecordingSender(Bonomi.BIM.Domain.Alerts.NotificationChannelKind kind) : Bonomi.BIM.Application.Monitoring.INotificationSender
{
    public Bonomi.BIM.Domain.Alerts.NotificationChannelKind Kind { get; } = kind;
    public List<(IReadOnlyDictionary<string, string> Settings, string? Secret, Bonomi.BIM.Application.Monitoring.OutgoingNotification Message)> Sent { get; } = new();
    public int FailNext { get; set; }

    public Task SendAsync(IReadOnlyDictionary<string, string> settings, string? secret, Bonomi.BIM.Application.Monitoring.OutgoingNotification message, CancellationToken ct)
    {
        if (FailNext > 0) { FailNext--; throw new HttpRequestException("503 Service Unavailable"); }
        Sent.Add((settings, secret, message));
        return Task.CompletedTask;
    }
}

internal sealed class FakeHealthProbe : Bonomi.BIM.Application.Monitoring.IHealthProbe
{
    private readonly IClock _clock;
    public FakeHealthProbe(IClock clock) => _clock = clock;
    public Func<Bonomi.BIM.Domain.Applications.HealthEndpoint, Bonomi.BIM.Domain.Applications.HealthCheckResult?>? Next { get; set; }
    public bool Up { get; set; } = true;
    public int DurationMs { get; set; } = 40;
    public DateTimeOffset? CertificateExpiresAt { get; set; }
    public int Calls { get; private set; }

    public Task<Bonomi.BIM.Domain.Applications.HealthCheckResult> CheckAsync(Bonomi.BIM.Domain.Applications.HealthEndpoint endpoint, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(Next?.Invoke(endpoint) ?? new Bonomi.BIM.Domain.Applications.HealthCheckResult(_clock.UtcNow, Up, Up ? 200 : 503, DurationMs,
            Up ? null : "HTTP 503", CertificateExpiresAt));
    }
}
