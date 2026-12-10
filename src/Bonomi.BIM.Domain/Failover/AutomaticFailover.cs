using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.Domain.Failover;

/// <summary>Política do failover automático de um grupo (SDD §22.2).</summary>
public sealed record AutomaticFailoverPolicy(int DetectionSeconds, int MaxDataLossSeconds, int CooldownMinutes, Guid? PreferredTargetMemberId)
{
    public static readonly AutomaticFailoverPolicy Default = new(90, 300, 60, null);

    public void Validate()
    {
        if (DetectionSeconds is < 30 or > 900) throw new DomainException("Tempo de detecção entre 30 e 900 segundos.");
        if (MaxDataLossSeconds is < 0 or > 3600) throw new DomainException("Perda máxima aceita entre 0 e 3600 segundos.");
        if (CooldownMinutes is < 10 or > 1440) throw new DomainException("Intervalo mínimo entre 10 e 1440 minutos.");
    }
}

public enum AutomaticFailoverState { Disabled, Monitoring, Suspect, Blocked, Triggered }

/// <summary>Réplica candidata: cadeia íntegra, agente no ar e ponto de recuperação (fim do último backup restaurado).</summary>
public sealed record CandidateReplica(Guid MemberId, bool ChainIntact, bool AgentOnline, DateTimeOffset? RecoveryPoint);

public sealed record AutomaticFailoverInput(
    ReplicationGroup Group,
    IReadOnlyList<QuorumVote> Votes,
    DateTimeOffset? PrimaryAgentLastContact,
    bool PrimarySelfFenced,
    IReadOnlyList<CandidateReplica> Candidates,
    DateTimeOffset? PrimaryLastBackupAt,
    DateTimeOffset? LastFailoverAt,
    bool PrimaryInMaintenance,
    bool OperationActive,
    DateTimeOffset Now);

public sealed record AutomaticFailoverDecision(
    AutomaticFailoverState State, bool Unanimous, Guid? TargetMemberId, IReadOnlyList<string> Reasons, int? SecondsRemaining);

/// <summary>
/// Decide o failover automático (SDD §22.3). Exige unanimidade dos votantes por todo o tempo de detecção e a prova de
/// que o primário não grava mais (auto-isolamento confirmado ou arrendamento vencido). Na dúvida, não promove.
/// </summary>
public static class AutomaticFailoverDecider
{
    public static readonly TimeSpan VoteMaxAge = TimeSpan.FromSeconds(60);
    /// <summary>Sem falar com o BIM por este tempo, o primário isolado se põe em READ_ONLY (§22.1, barreira 2).</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    /// <summary>Folga para o ciclo do agente isolado (timeout do gRPC, sondas, intervalo do ciclo); ver §22.8.</summary>
    public static readonly TimeSpan LeaseMargin = TimeSpan.FromSeconds(90);
    /// <summary>Silêncio do agente do primário exigido antes de promover sem confirmação do auto-isolamento.</summary>
    public static TimeSpan SilenceBeforePromotion => Lease + LeaseMargin;

    public static AutomaticFailoverDecision Decide(AutomaticFailoverInput i)
    {
        var g = i.Group;
        if (g.FailoverMode != FailoverMode.Automatic || g.AutomaticPolicy is not { } policy)
            return new(AutomaticFailoverState.Disabled, false, null, [], null);

        var fresh = i.Votes.Where(v => v.PrimaryMemberId == g.PrimaryMemberId && v.ObservedAt <= i.Now && i.Now - v.ObservedAt <= VoteMaxAge)
            .GroupBy(v => v.VoterId).ToDictionary(x => x.Key, x => x.OrderByDescending(v => v.ObservedAt).First());
        var unanimous = g.VoterIds.All(id => fresh.TryGetValue(id, out var v) && v.PrimaryUnavailable);

        // Os bloqueios aparecem mesmo com o primário saudável: quem olha a tela sabe antes se o automático agiria (§22.7).
        var reasons = new List<string>();
        if (g.WitnessServerIds.Count == 0) reasons.Add("NoWitness");
        if (g.IsPaused) reasons.Add("GroupPaused");
        if (g.Status is SynchronizationState.FailoverInProgress or SynchronizationState.Rebuilding || i.OperationActive) reasons.Add("GroupBusy");
        if (i.PrimaryInMaintenance) reasons.Add("PrimaryInMaintenance");
        if (i.LastFailoverAt is { } last && i.Now - last < TimeSpan.FromMinutes(policy.CooldownMinutes)) reasons.Add("Cooldown");

        var target = PickTarget(i, policy, reasons);
        if (!unanimous)
            return reasons.Count > 0 ? new(AutomaticFailoverState.Blocked, false, null, reasons, null) : new(AutomaticFailoverState.Monitoring, false, null, [], null);

        var since = g.SuspectedSince ?? i.Now;
        var detectionLeft = TimeSpan.FromSeconds(policy.DetectionSeconds) - (i.Now - since);
        var fenceLeft = i.PrimarySelfFenced || i.PrimaryAgentLastContact is null ? TimeSpan.Zero
            : SilenceBeforePromotion - (i.Now - i.PrimaryAgentLastContact.Value);
        var left = detectionLeft > fenceLeft ? detectionLeft : fenceLeft;

        if (reasons.Count > 0) return new(AutomaticFailoverState.Blocked, true, null, reasons, null);
        if (left > TimeSpan.Zero) return new(AutomaticFailoverState.Suspect, true, target, [], (int)Math.Ceiling(left.TotalSeconds));
        return new(AutomaticFailoverState.Triggered, true, target, [], 0);
    }

    private static Guid? PickTarget(AutomaticFailoverInput i, AutomaticFailoverPolicy policy, List<string> reasons)
    {
        var eligible = i.Candidates.Where(c => i.Group.IsSecondary(c.MemberId) && c.ChainIntact && c.AgentOnline && c.RecoveryPoint is not null
            && Loss(i.PrimaryLastBackupAt, c.RecoveryPoint!.Value) <= policy.MaxDataLossSeconds).ToList();
        if (eligible.Count == 0)
        {
            reasons.Add("NoEligibleReplica");
            return null;
        }
        if (policy.PreferredTargetMemberId is { } preferred && eligible.Any(c => c.MemberId == preferred)) return preferred;
        return eligible.OrderByDescending(c => c.RecoveryPoint).First().MemberId;
    }

    public static double Loss(DateTimeOffset? primaryLastBackup, DateTimeOffset recoveryPoint)
        => primaryLastBackup is { } lb ? Math.Max(0, (lb - recoveryPoint).TotalSeconds) : 0;
}
