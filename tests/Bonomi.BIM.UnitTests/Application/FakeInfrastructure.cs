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
