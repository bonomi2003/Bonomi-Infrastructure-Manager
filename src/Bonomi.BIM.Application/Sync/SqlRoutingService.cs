using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Agents;
using Bonomi.BIM.Contracts.Sync;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.Application.Sync;

/// <summary>Endereço SQL fixo das aplicações (SDD §41): quem usa, para onde vai e o que cada agente confirmou.</summary>
public sealed class SqlRoutingService(IServerRepository servers, ISyncRepository sync, IAuditLog audit, IClock clock, IRealtimeNotifier? notifier = null)
{
    private readonly IRealtimeNotifier _notifier = notifier ?? NullRealtimeNotifier.Instance;

    public async Task<SqlRoutingDto> ConfigureAsync(Guid groupId, SqlRoutingRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await GroupAsync(groupId, ct);
        var ids = (req.ServerIds ?? []).Distinct().ToList();
        foreach (var id in ids)
            if (await servers.GetAsync(id, ct) is not { Agent: { IsRevoked: false, CertificateThumbprint: not null } })
                throw new DomainException("Cada servidor de aplicação precisa de um agente ativo no canal mTLS.");
        foreach (var other in (await sync.ListGroupsAsync(ct)).Where(o => o.Id != g.Id && o.SqlRoutingPort == req.Port))
            if (other.SqlRoutingServerIds.Intersect(ids).Any())
                throw new ConflictException($"A porta {req.Port} já é o endereço SQL fixo do grupo '{other.Name}' no mesmo servidor. Use outra porta.");
        g.ConfigureSqlRouting(req.Port, ids, now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "sync.sql-routing", $"sync-group/{g.Id}", "Success",
            g.HasSqlRouting ? $"nome={g.Name} porta={g.SqlRoutingPort} servidores={string.Join(',', ids)}" : $"nome={g.Name} desligado", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.SyncChangedAsync(g.Id, ct);
        return await ToDtoAsync(g, ct);
    }

    public async Task<SqlRoutingDto> GetAsync(Guid groupId, CancellationToken ct) => await ToDtoAsync(await GroupAsync(groupId, ct), ct);

    /// <summary>Canal do agente: grava o estado das rotas dele e devolve as vigentes (D86).</summary>
    public async Task<IReadOnlyList<SqlRoute>> SyncAsync(Guid agentId, string thumbprint, IReadOnlyList<SqlRouteStatus> statuses, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var server = await servers.AuthenticateCertificateAsync(agentId, thumbprint, now, ct);
        var groups = (await sync.ListGroupsAsync(ct)).Where(g => g.SqlRoutingServerIds.Contains(server.Id)).ToList();
        var changed = new List<Guid>();
        foreach (var g in groups)
        {
            if (statuses.LastOrDefault(s => s.GroupId == g.Id) is not { } status) continue;
            var state = (await sync.ListRouteStatesAsync(g.Id, ct)).FirstOrDefault(s => s.ServerId == server.Id);
            if (state is null) await sync.AddRouteStateAsync(state = SqlRouteState.Create(g.Id, server.Id, now), ct);
            var before = state.Endpoint;
            var candidates = Candidates(g);
            if (state.Apply(status.Generation, status.Port, status.Endpoint, status.Listening, status.Error, status.ActiveConnections,
                    candidates.Intersect(status.Unreachable, StringComparer.OrdinalIgnoreCase).ToList(), now)) changed.Add(g.Id);
            if (state.Endpoint != before)
                await audit.RecordAsync(new AuditRecord($"agent/{agentId}", "mtls", "sync.sql-routing.applied", $"sync-group/{g.Id}/server/{server.Id}", "Success",
                    $"destino={state.Endpoint} geracao={state.Generation}", now), ct);
        }
        if (statuses.Count > 0) await servers.SaveChangesAsync(ct);
        foreach (var id in changed) await _notifier.SyncChangedAsync(id, ct);
        return groups.Select(g => new SqlRoute(g.Id, g.SqlRoutingPort!.Value, g.WriteEndpoint, g.Generation, Candidates(g))).ToList();
    }

    private static List<string> Candidates(ReplicationGroup g)
        => g.Members.Select(m => m.SqlEndpoint).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private async Task<ReplicationGroup> GroupAsync(Guid id, CancellationToken ct)
        => await sync.GetGroupAsync(id, ct) ?? throw new NotFoundException("Grupo não encontrado.");

    private async Task<SqlRoutingDto> ToDtoAsync(ReplicationGroup g, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var states = await sync.ListRouteStatesAsync(g.Id, ct);
        var list = new List<SqlRouteServerDto>();
        foreach (var id in g.SqlRoutingServerIds)
        {
            var s = states.FirstOrDefault(x => x.ServerId == id);
            list.Add(new SqlRouteServerDto(id, (await servers.GetAsync(id, ct))?.Name ?? "", SqlRouteState.Evaluate(g, s, now).ToString(),
                s?.Endpoint, s?.Error, s?.ActiveConnections ?? 0, s?.Unreachable ?? [], s?.ReportedAt));
        }
        return new SqlRoutingDto(g.SqlRoutingPort ?? DefaultPort, list);
    }

    public const int DefaultPort = 14330;
}
