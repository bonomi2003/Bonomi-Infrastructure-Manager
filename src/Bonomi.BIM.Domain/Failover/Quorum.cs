namespace Bonomi.BIM.Domain.Failover;

/// <summary>Voto de um nó independente (witness ou BIM) sobre a indisponibilidade do primário.</summary>
public sealed record QuorumVote(Guid VoterId, Guid PrimaryMemberId, bool PrimaryUnavailable, DateTimeOffset ObservedAt);

public sealed record QuorumDecision(bool Reached, int Votes, int Required, Guid? SubjectMemberId);

/// <summary>Quórum por maioria estrita dos votantes configurados (RF107, CT014).</summary>
public static class QuorumEvaluator
{
    public const int MinimumVoters = 3;

    public static QuorumDecision Evaluate(IReadOnlyCollection<Guid> configuredVoters, IEnumerable<QuorumVote> votes, DateTimeOffset now, TimeSpan maxVoteAge)
    {
        var voters = configuredVoters.ToHashSet();
        if (voters.Count < MinimumVoters)
            throw new DomainException($"Quórum exige ao menos {MinimumVoters} votantes independentes.");

        var required = voters.Count / 2 + 1;

        var best = votes
            .Where(v => voters.Contains(v.VoterId) && v.PrimaryUnavailable && now - v.ObservedAt <= maxVoteAge && v.ObservedAt <= now)
            .GroupBy(v => v.PrimaryMemberId)
            .Select(g => (Subject: g.Key, Count: g.Select(v => v.VoterId).Distinct().Count()))
            .OrderByDescending(x => x.Count)
            .FirstOrDefault();

        return best.Count >= required
            ? new QuorumDecision(true, best.Count, required, best.Subject)
            : new QuorumDecision(false, best.Count, required, best.Count > 0 ? best.Subject : null);
    }
}
