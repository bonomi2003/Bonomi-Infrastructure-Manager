namespace Bonomi.BIM.Domain.Failover;

/// <summary>
/// Último voto de um votante sobre o primário de um grupo (SDD §16.2). Um por (grupo, votante). O próprio agente do
/// primário também grava aqui se alcança o SQL Server; esse registro alimenta o voto do BIM, não conta como votante.
/// </summary>
public sealed class QuorumVoteRecord
{
    private QuorumVoteRecord() { }

    public Guid Id { get; private set; }
    public Guid GroupId { get; private set; }
    public Guid VoterId { get; private set; }
    public Guid SubjectMemberId { get; private set; }
    public bool PrimaryUnavailable { get; private set; }
    public int ConsecutiveFailures { get; private set; }
    public DateTimeOffset ObservedAt { get; private set; }

    public static QuorumVoteRecord Create(Guid groupId, Guid voterId, Guid subjectMemberId, bool unavailable, int failures, DateTimeOffset observedAt)
    {
        var v = new QuorumVoteRecord { Id = Guid.CreateVersion7(observedAt), GroupId = groupId, VoterId = voterId };
        v.Update(subjectMemberId, unavailable, failures, observedAt);
        return v;
    }

    public void Update(Guid subjectMemberId, bool unavailable, int failures, DateTimeOffset observedAt)
    {
        SubjectMemberId = subjectMemberId;
        PrimaryUnavailable = unavailable;
        ConsecutiveFailures = Math.Clamp(failures, 0, 1000);
        ObservedAt = observedAt;
    }

    public QuorumVote ToVote() => new(VoterId, SubjectMemberId, PrimaryUnavailable, ObservedAt);
}
