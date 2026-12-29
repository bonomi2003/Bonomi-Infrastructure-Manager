using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.Application.Failover;

/// <summary>Endereço SQL fixo dentro do failover (SDD §41, D89 e D90).</summary>
public sealed partial class FailoverService
{
    /// <summary>Prazo para os servidores de aplicação no ar confirmarem o novo primário.</summary>
    public static readonly TimeSpan RoutingTimeout = TimeSpan.FromSeconds(60);
    private const string RoutingNotReady = FailoverRehearsal.RoutingNotReady;
    private const string RoutingTargetWithoutEndpoint = FailoverRehearsal.RoutingTargetWithoutEndpoint;

    private sealed record RouteCheck(string Server, bool AgentOnline, SqlRouteHealth Health, IReadOnlyList<string> Unreachable);

    private async Task<IReadOnlyList<RouteCheck>> RoutesAsync(ReplicationGroup g, DateTimeOffset now, CancellationToken ct)
    {
        var states = await sync.ListRouteStatesAsync(g.Id, ct);
        var list = new List<RouteCheck>();
        foreach (var id in g.SqlRoutingServerIds)
        {
            var state = states.FirstOrDefault(s => s.ServerId == id);
            list.Add(new RouteCheck((await servers.GetAsync(id, ct))?.Name ?? id.ToString(), await AgentOnlineAsync(id, now, ct),
                SqlRouteState.Evaluate(g, state, now), state?.Unreachable ?? []));
        }
        return list;
    }

    /// <summary>D90: na troca planejada, cada servidor de aplicação no ar precisa estar encaminhando e alcançar o SQL do alvo.</summary>
    private async Task<IReadOnlyList<string>> RoutingReasonsAsync(ReplicationGroup g, ReplicationMember target, bool planned, DateTimeOffset now, CancellationToken ct)
    {
        if (!g.HasSqlRouting) return [];
        if (target.SqlEndpoint is not { } endpoint) return [RoutingTargetWithoutEndpoint];
        if (!planned) return [];
        return (await RoutesAsync(g, now, ct)).Any(r => r.AgentOnline
            && (r.Health != SqlRouteHealth.Ready || r.Unreachable.Contains(endpoint, StringComparer.OrdinalIgnoreCase))) ? [RoutingNotReady] : [];
    }

    /// <summary>D89: a etapa termina quando todos os servidores no ar confirmam. Fora do ar não segura: o agente se corrige ao voltar.</summary>
    private async Task<string?> ConfirmRoutesAsync(FailoverExecution op, ReplicationGroup g, DateTimeOffset now, CancellationToken ct)
    {
        const FailoverStepType step = FailoverStepType.UpdateRouting;
        var routes = await RoutesAsync(g, now, ct);
        var pending = routes.Where(r => r.AgentOnline && r.Health != SqlRouteHealth.Ready).Select(r => r.Server).ToList();
        if (pending.Count > 0)
        {
            var started = op.Steps.Single(s => s.Type == step).StartedAt ?? now;
            return now - started <= RoutingTimeout ? null
                : $"O banco já está promovido, mas o endereço SQL fixo não confirmou {g.WriteEndpoint} em: {string.Join(", ", pending)}. Confira o agente e retome.";
        }
        var ready = routes.Where(r => r.AgentOnline).Select(r => r.Server).ToList();
        var offline = routes.Where(r => !r.AgentOnline).Select(r => r.Server).ToList();
        op.CompleteStep(step, now, $"endpoint de escrita: {g.WriteEndpoint}; endereço fixo confirmado em: {(ready.Count > 0 ? string.Join(", ", ready) : "nenhum servidor")}"
            + (offline.Count > 0 ? $"; fora do ar: {string.Join(", ", offline)} (atualiza ao voltar)" : ""));
        return null;
    }
}
