using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Domain.Audit;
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
