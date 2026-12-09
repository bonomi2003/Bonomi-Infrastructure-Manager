using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.UnitTests.Failover;

internal sealed class FailoverTestData
{
    public static readonly DateTimeOffset Now = new(2026, 12, 9, 15, 0, 0, TimeSpan.Zero);
    public Guid Sql01 { get; } = Guid.NewGuid();
    public Guid Sql02 { get; } = Guid.NewGuid();
    public Guid WitnessA { get; } = Guid.NewGuid();
    public Guid WitnessB { get; } = Guid.NewGuid();
    public Guid Bim { get; } = Guid.NewGuid();
    public ReplicationGroup Group { get; }

    public FailoverTestData(FailoverMode mode = FailoverMode.Manual)
    {
        Group = ReplicationGroup.Create(new ReplicationGroupDefinition(
            EnvironmentId: Guid.NewGuid(), Name: "SQL-FIADO-01",
            PrimaryServerId: Sql01, SecondaryServerIds: new[] { Sql02 },
            SynchronizationIntervalSeconds: 30, Lag: new LagThresholds(60, 120), FailoverMode: mode,
            Databases: new[] { "FiadoDigital" }, ShippingPaths: new Dictionary<Guid, string> { [Sql02] = @"\\SQL-02\bim-inbox" }), Now);
    }

    public Guid SecondaryMemberId => Group.Members.Single(m => m.ServerId == Sql02).Id;
    public Guid PrimaryMemberId => Group.PrimaryMemberId;

    public IReadOnlyCollection<Guid> Voters => new[] { WitnessA, WitnessB, Bim };

    public QuorumDecision Quorum(params Guid[] votersSayingDown)
        => QuorumEvaluator.Evaluate(Voters,
            votersSayingDown.Select(v => new QuorumVote(v, Group.PrimaryMemberId, PrimaryUnavailable: true, Now.AddSeconds(-5))).ToList(),
            Now, maxVoteAge: TimeSpan.FromSeconds(30));

    public FencingProof Fenced(FencingMethod method = FencingMethod.ProviderPowerOff, bool confirmed = true)
        => new(Group.PrimaryMemberId, method, confirmed, Group.Generation, Now.AddSeconds(-2));

    public FailoverApproval Approval(TimeSpan? validFor = null, long? generation = null, AccessRole role = AccessRole.Approver)
        => new(Guid.NewGuid(), role, Now.AddMinutes(-1), Now.Add(validFor ?? TimeSpan.FromMinutes(10)), generation ?? Group.Generation);

    public FailoverRequest ValidRequest() => new(
        Group, SecondaryMemberId, ReplicaChainIntact: true,
        Quorum(WitnessA, Bim), Fenced(), Approval(), Automatic: false, Now);
}
