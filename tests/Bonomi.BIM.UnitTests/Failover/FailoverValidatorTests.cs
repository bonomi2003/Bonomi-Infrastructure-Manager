using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.UnitTests.Failover;

[Trait("Module", "MOD-08")]
public class FailoverValidatorTests
{
    private readonly FailoverTestData _d = new();

    [Fact, Trait("Req", "CT016")]
    public void All_conditions_met_allows_promotion()
    {
        var result = FailoverValidator.Validate(_d.ValidRequest());
        Assert.True(result.IsAllowed, string.Join(",", result.Reasons));
        Assert.Empty(result.Reasons);
    }

    [Fact, Trait("Req", "CT014")]
    public void Without_quorum_promotion_is_blocked()
    {
        var req = _d.ValidRequest() with { Quorum = _d.Quorum(_d.WitnessA) }; // 1 de 3
        var result = FailoverValidator.Validate(req);
        Assert.False(result.IsAllowed);
        Assert.Contains(FailoverBlockReason.QuorumNotReached, result.Reasons);
    }

    [Fact, Trait("Req", "CT015")]
    public void Unconfirmed_fencing_blocks_promotion()
    {
        var req = _d.ValidRequest() with { Fencing = _d.Fenced(confirmed: false) };
        Assert.Contains(FailoverBlockReason.FencingNotConfirmed, FailoverValidator.Validate(req).Reasons);
    }

    [Fact, Trait("Req", "CT015")]
    public void Missing_fencing_blocks_promotion()
    {
        var req = _d.ValidRequest() with { Fencing = null };
        Assert.Contains(FailoverBlockReason.FencingNotConfirmed, FailoverValidator.Validate(req).Reasons);
    }

    [Theory, Trait("Req", "RF106")]
    [InlineData(FencingMethod.HeartbeatLoss)]
    [InlineData(FencingMethod.DnsChange)]
    [InlineData(FencingMethod.DistributedLock)]
    public void Weak_fencing_methods_are_not_accepted(FencingMethod method)
    {
        var req = _d.ValidRequest() with { Fencing = _d.Fenced(method) };
        Assert.Contains(FailoverBlockReason.FencingMethodNotAccepted, FailoverValidator.Validate(req).Reasons);
    }

    [Fact]
    public void Fencing_of_another_member_does_not_count()
    {
        var req = _d.ValidRequest() with { Fencing = _d.Fenced() with { MemberId = _d.SecondaryMemberId } };
        Assert.Contains(FailoverBlockReason.FencingNotConfirmed, FailoverValidator.Validate(req).Reasons);
    }

    [Fact, Trait("Req", "RF104")]
    public void Broken_replica_chain_blocks_promotion()
    {
        var req = _d.ValidRequest() with { ReplicaChainIntact = false };
        Assert.Contains(FailoverBlockReason.ReplicaChainBroken, FailoverValidator.Validate(req).Reasons);
    }

    [Fact, Trait("Req", "RF097")]
    public void Target_must_be_a_secondary_of_the_group()
    {
        Assert.Contains(FailoverBlockReason.TargetNotSecondary,
            FailoverValidator.Validate(_d.ValidRequest() with { TargetMemberId = _d.PrimaryMemberId }).Reasons);
        Assert.Contains(FailoverBlockReason.TargetNotSecondary,
            FailoverValidator.Validate(_d.ValidRequest() with { TargetMemberId = Guid.NewGuid() }).Reasons);
    }

    [Fact, Trait("Req", "RF103")]
    public void Manual_failover_requires_valid_approval()
    {
        Assert.Contains(FailoverBlockReason.ApprovalMissing,
            FailoverValidator.Validate(_d.ValidRequest() with { Approval = null }).Reasons);
        Assert.Contains(FailoverBlockReason.ApprovalExpired,
            FailoverValidator.Validate(_d.ValidRequest() with { Approval = _d.Approval(TimeSpan.FromMinutes(-2)) }).Reasons);
        Assert.Contains(FailoverBlockReason.ApprovalForAnotherGeneration,
            FailoverValidator.Validate(_d.ValidRequest() with { Approval = _d.Approval(generation: 99) }).Reasons);
        Assert.Contains(FailoverBlockReason.ApproverNotAuthorized,
            FailoverValidator.Validate(_d.ValidRequest() with { Approval = _d.Approval(role: AccessRole.Operator) }).Reasons);
    }

    [Fact, Trait("Req", "RF102")]
    public void Automatic_failover_requires_policy_enabled()
    {
        var req = _d.ValidRequest() with { Automatic = true, Approval = null };
        Assert.Contains(FailoverBlockReason.AutomaticFailoverDisabled, FailoverValidator.Validate(req).Reasons);

        var auto = new FailoverTestData(FailoverMode.Automatic);
        var autoReq = auto.ValidRequest() with { Automatic = true, Approval = null };
        Assert.True(FailoverValidator.Validate(autoReq).IsAllowed);
    }

    [Fact]
    public void Collects_all_reasons_at_once()
    {
        var req = _d.ValidRequest() with { Approval = null, Fencing = null, ReplicaChainIntact = false };
        var reasons = FailoverValidator.Validate(req).Reasons;
        Assert.True(reasons.Count >= 3);
    }

    [Fact, Trait("Req", "RF111")]
    public void Planned_switchover_needs_no_quorum_nor_declared_fencing()
    {
        var r = FailoverValidator.Validate(_d.ValidRequest() with { Quorum = _d.Quorum(), Fencing = null, Planned = true });
        Assert.True(r.IsAllowed, string.Join(",", r.Reasons));
    }

    [Fact, Trait("Req", "RF103")]
    public void Planned_switchover_still_needs_approval_and_healthy_replica()
    {
        var r = FailoverValidator.Validate(_d.ValidRequest() with { Quorum = _d.Quorum(), Fencing = null, Planned = true, Approval = null, ReplicaChainIntact = false });
        Assert.Contains(FailoverBlockReason.ApprovalMissing, r.Reasons);
        Assert.Contains(FailoverBlockReason.ReplicaChainBroken, r.Reasons);
    }
}
