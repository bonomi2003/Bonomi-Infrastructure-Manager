using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.UnitTests.Failover;

[Trait("Module", "MOD-08")]
public class PromotionAndAuthorityTests
{
    private readonly FailoverTestData _d = new();
    private static DateTimeOffset Now => FailoverTestData.Now;

    [Fact, Trait("Req", "CT016")]
    public void Promotion_increments_generation_and_swaps_roles()
    {
        var oldPrimary = _d.PrimaryMemberId;
        var validation = FailoverValidator.Validate(_d.ValidRequest());

        var lease = _d.Group.Promote(_d.SecondaryMemberId, validation, expectedGeneration: 1, Now);

        Assert.Equal(2, _d.Group.Generation);
        Assert.Equal(_d.SecondaryMemberId, _d.Group.PrimaryMemberId);
        Assert.Equal(MemberRole.Fenced, _d.Group.Members.Single(m => m.Id == oldPrimary).Role);
        Assert.Equal(2, lease.Generation);
        Assert.Equal(_d.SecondaryMemberId, lease.MemberId);
    }

    [Fact, Trait("Req", "RF105")]
    public void Cannot_promote_with_a_blocked_validation()
    {
        var validation = FailoverValidator.Validate(_d.ValidRequest() with { Fencing = null });
        Assert.Throws<DomainException>(() => _d.Group.Promote(_d.SecondaryMemberId, validation, 1, Now));
        Assert.Equal(1, _d.Group.Generation);
    }

    [Fact, Trait("Req", "CT024")]
    public void Repeating_promotion_for_same_generation_is_idempotent()
    {
        var validation = FailoverValidator.Validate(_d.ValidRequest());
        _d.Group.Promote(_d.SecondaryMemberId, validation, 1, Now);

        var lease = _d.Group.Promote(_d.SecondaryMemberId, validation, 1, Now.AddSeconds(10));

        Assert.Equal(2, _d.Group.Generation); // não houve segunda promoção
        Assert.Equal(2, lease.Generation);
    }

    [Fact, Trait("Req", "RF105")]
    public void Stale_expected_generation_is_rejected()
    {
        var validation = FailoverValidator.Validate(_d.ValidRequest());
        _d.Group.Promote(_d.SecondaryMemberId, validation, 1, Now);

        // alguém tenta promover o antigo primário com base na geração 1
        Assert.Throws<DomainException>(() => _d.Group.Promote(_d.PrimaryMemberId == _d.SecondaryMemberId ? Guid.NewGuid() : _d.PrimaryMemberId, validation, 1, Now));
    }

    [Fact, Trait("Req", "CT013")]
    public void Old_primary_returning_keeps_write_blocked()
    {
        var oldPrimary = _d.PrimaryMemberId;
        var oldLease = new AuthorityLease(oldPrimary, Generation: 1, Now.AddMinutes(-5), Now.AddHours(1));
        var validation = FailoverValidator.Validate(_d.ValidRequest());
        var newLease = _d.Group.Promote(_d.SecondaryMemberId, validation, 1, Now);

        Assert.False(_d.Group.AuthorizesWrite(oldLease, Now));
        Assert.True(_d.Group.AuthorizesWrite(newLease, Now));
    }

    [Fact]
    public void Expired_lease_does_not_authorize_write()
    {
        var lease = _d.Group.IssueLease(Now, TimeSpan.FromSeconds(30));
        Assert.True(_d.Group.AuthorizesWrite(lease, Now.AddSeconds(10)));
        Assert.False(_d.Group.AuthorizesWrite(lease, Now.AddSeconds(31)));
    }
}
