using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Contracts.Failover;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.Application.Failover;

/// <summary>Failover automático (RF102, SDD §22): política por grupo e o monitor que decide a cada poucos segundos.</summary>
public sealed partial class FailoverService
{
    public static readonly TimeSpan AutomaticInterval = TimeSpan.FromSeconds(5);

    /// <summary>Liga é pré-aprovação (§22.2): a API exige sync.manage e failover.approve.</summary>
    public async Task<AutomaticFailoverDto> ConfigureAutomaticAsync(Guid groupId, AutomaticFailoverRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await GroupAsync(groupId, ct);
        if (req.Enabled)
        {
            Guid? preferred = null;
            if (req.PreferredTargetServerId is { } sid)
                preferred = (g.MemberFor(sid) ?? throw new DomainException("O alvo preferido não é membro do grupo.")).Id;
            g.EnableAutomaticFailover(new AutomaticFailoverPolicy(req.DetectionSeconds, req.MaxDataLossSeconds, req.CooldownMinutes, preferred), actor.Name, now);
            await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "failover.automatic.enable", $"sync-group/{g.Id}", "Success",
                $"deteccao_s={req.DetectionSeconds} perda_max_s={req.MaxDataLossSeconds} intervalo_min={req.CooldownMinutes} alvo={req.PreferredTargetServerId}", now), ct);
        }
        else if (g.FailoverMode == FailoverMode.Automatic)
        {
            g.DisableAutomaticFailover(now);
            await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "failover.automatic.disable", $"sync-group/{g.Id}", "Success", $"nome={g.Name}", now), ct);
        }
        await servers.SaveChangesAsync(ct);
        await _notifier.SyncChangedAsync(g.Id, ct);
        return await AutomaticDtoAsync(g, await DecideAsync(g, now, ct), ct);
    }

    public async Task<AutomaticFailoverDto> GetAutomaticAsync(Guid groupId, CancellationToken ct)
    {
        var g = await GroupAsync(groupId, ct);
        return await AutomaticDtoAsync(g, await DecideAsync(g, clock.UtcNow, ct), ct);
    }

    public async Task<IReadOnlyList<Guid>> ListAutomaticGroupsAsync(CancellationToken ct)
        => (await sync.ListGroupsAsync(ct)).Where(g => g.FailoverMode == FailoverMode.Automatic).Select(g => g.Id).ToList();

    /// <summary>Um passo do monitor (§22.3): atualiza a suspeita, audita mudanças e dispara a operação quando tudo confirma.</summary>
    public async Task<AutomaticFailoverDto> EvaluateAutomaticAsync(Guid groupId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await GroupAsync(groupId, ct);
        var d = await DecideAsync(g, now, ct);
        var changed = false;

        if (d.State == AutomaticFailoverState.Disabled) return await AutomaticDtoAsync(g, d, ct);
        if (d.Unanimous && g.MarkSuspect(now))
        {
            changed = true;
            await audit.RecordAsync(new AuditRecord("bim", "automatic-failover", "failover.automatic.suspect", $"sync-group/{g.Id}", "Warning",
                $"nome={g.Name} todos os votantes dizem que o primario caiu; isolamento pedido ao primario", now), ct);
        }
        else if (!d.Unanimous && g.ClearSuspect())
        {
            changed = true;
            await audit.RecordAsync(new AuditRecord("bim", "automatic-failover", "failover.automatic.cleared", $"sync-group/{g.Id}", "Success",
                $"nome={g.Name} primario voltou a responder antes do failover", now), ct);
        }

        // Grupo ocupado (inclusive pela própria operação automática) não vira alerta de bloqueio.
        if (g.SetAutomaticState(d.State.ToString()) && d.State == AutomaticFailoverState.Blocked && d.Reasons.Any(r => r != "GroupBusy"))
        {
            changed = true;
            await audit.RecordAsync(new AuditRecord("bim", "automatic-failover", "failover.automatic.blocked", $"sync-group/{g.Id}", "Failed",
                $"nome={g.Name} motivos={string.Join(',', d.Reasons)}", now), ct);
        }

        if (d.State == AutomaticFailoverState.Triggered && d.TargetMemberId is { } target)
        {
            var targetServer = g.Members.Single(m => m.Id == target).ServerId;
            var evidence = $"todos os {g.VoterIds.Count} votantes confirmaram a queda desde {g.SuspectedSince:O}; "
                + (g.PrimarySelfFencedAt is { } at ? $"primário confirmou o auto-isolamento em {at:O}" : $"agente do primário calado além do arrendamento ({(int)AutomaticFailoverDecider.SilenceBeforePromotion.TotalSeconds} s)");
            var op = FailoverExecution.StartAutomatic(g.Id, target, g.Generation, evidence, now);
            await failovers.AddAsync(op, ct);
            await audit.RecordAsync(new AuditRecord("bim", "automatic-failover", "failover.automatic.started", $"failover/{op.Id}", "Success",
                $"grupo={g.Name} alvo={targetServer} geracao={g.Generation} {evidence}", now), ct);
            changed = true;
            await servers.SaveChangesAsync(ct);
            await _notifier.FailoverChangedAsync(op.Id, ct);
        }

        if (changed)
        {
            await servers.SaveChangesAsync(ct);
            await _notifier.SyncChangedAsync(g.Id, ct);
        }
        return await AutomaticDtoAsync(g, d, ct);
    }

    private async Task ReturnToManualAsync(FailoverExecution op, DateTimeOffset now, CancellationToken ct)
    {
        var g = await GroupAsync(op.ReplicationGroupId, ct);
        if (g.FailoverMode != FailoverMode.Automatic) return;
        g.DisableAutomaticFailover(now);
        await audit.RecordAsync(new AuditRecord("bim", "automatic-failover", "failover.automatic.disable", $"sync-group/{g.Id}", "Success",
            $"nome={g.Name} volta para manual depois do failover automatico; religue depois da reconstrucao", now), ct);
    }

    private async Task<AutomaticFailoverDecision> DecideAsync(ReplicationGroup g, DateTimeOffset now, CancellationToken ct)
    {
        if (g.FailoverMode != FailoverMode.Automatic) return new(AutomaticFailoverState.Disabled, false, null, [], null);
        var (_, _, votes) = await QuorumWithVotesAsync(g, now, ct);
        var primary = await servers.GetAsync(g.Members.Single(m => m.Id == g.PrimaryMemberId).ServerId, ct);

        var states = await sync.ListStatesAsync(g.Id, ct);
        var candidates = new List<CandidateReplica>();
        foreach (var m in g.Members.Where(m => m.Role == MemberRole.Secondary))
        {
            var mine = g.Databases.Select(db => states.FirstOrDefault(s => s.MemberId == m.Id && string.Equals(s.DatabaseName, db, StringComparison.OrdinalIgnoreCase))).ToList();
            var intact = mine.All(s => s is { RestoredLsn: not null, BlockReason: null }
                && string.Equals(s.SqlState, "RESTORING", StringComparison.OrdinalIgnoreCase)
                && ReplicaHealth.Evaluate(g, s, now).State is not (SynchronizationState.Disconnected or SynchronizationState.Failed));
            var rp = mine.All(s => s?.LastRestoredBackupFinishedAt is not null) ? mine.Min(s => s!.LastRestoredBackupFinishedAt) : null;
            candidates.Add(new CandidateReplica(m.Id, intact, await AgentOnlineAsync(m.ServerId, now, ct), rp));
        }

        var history = await failovers.ListAsync(g.Id, 20, ct);
        var lastFailover = history.Where(o => o.Kind != FailoverKind.Rebuild && o.StartedAt is not null).Select(o => o.StartedAt).Max();
        var selfFenced = g.PrimarySelfFencedAt is { } f && g.SuspectedSince is { } since && f >= since;

        return AutomaticFailoverDecider.Decide(new AutomaticFailoverInput(g, votes, primary?.LastHeartbeatAt, selfFenced, candidates,
            await PrimaryLastBackupAsync(g, g.Generation, ct), lastFailover, primary?.InMaintenance == true,
            await failovers.HasActiveAsync(g.Id, ct), now));
    }

    private async Task<AutomaticFailoverDto> AutomaticDtoAsync(ReplicationGroup g, AutomaticFailoverDecision d, CancellationToken ct)
    {
        var p = g.AutomaticPolicy ?? AutomaticFailoverPolicy.Default;
        Guid? preferredServer = p.PreferredTargetMemberId is { } pm ? g.Members.FirstOrDefault(m => m.Id == pm)?.ServerId : null;
        string? targetName = null;
        if (d.TargetMemberId is { } t && g.Members.FirstOrDefault(m => m.Id == t) is { } tm) targetName = (await servers.GetAsync(tm.ServerId, ct))?.Name;
        return new AutomaticFailoverDto(g.Id, g.FailoverMode == FailoverMode.Automatic, p.DetectionSeconds, p.MaxDataLossSeconds, p.CooldownMinutes,
            preferredServer, g.AutomaticEnabledBy, g.AutomaticEnabledAt, d.State.ToString(), d.Reasons.Select(Describe).ToList(), d.SecondsRemaining,
            g.SuspectedSince, targetName, g.PrimarySelfFencedAt is not null);
    }
}
