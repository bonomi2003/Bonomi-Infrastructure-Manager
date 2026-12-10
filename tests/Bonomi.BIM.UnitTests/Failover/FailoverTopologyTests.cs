using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.UnitTests.Failover;

[Trait("Module", "MOD-08")]
public class FailoverTopologyTests
{
    private readonly FailoverTestData _d = new();
    private static DateTimeOffset Now => FailoverTestData.Now;

    private void Configure(params Guid[] witnesses) => _d.Group.ConfigureFailover(
        new Dictionary<Guid, string> { [_d.Sql01] = "sql01:1433", [_d.Sql02] = "10.0.0.12:1433" }, witnesses, Now);

    [Fact, Trait("Req", "RF107")]
    public void Voters_are_bim_secondaries_and_witnesses()
    {
        Configure(_d.WitnessA);

        Assert.Equal(new[] { ReplicationGroup.BimVoterId, _d.Sql02, _d.WitnessA }.Order(), _d.Group.VoterIds.Order());
        Assert.Equal("sql01:1433", _d.Group.WriteEndpoint);
    }

    [Theory]
    [InlineData("sql01")]
    [InlineData("sql01:0")]
    [InlineData("sql01:70000")]
    [InlineData("sql 01:1433")]
    [InlineData(":1433")]
    public void Sql_endpoint_must_be_host_and_port(string endpoint)
        => Assert.Throws<DomainException>(() => _d.Group.ConfigureFailover(new Dictionary<Guid, string> { [_d.Sql01] = endpoint }, [], Now));

    [Fact]
    public void Witness_cannot_be_a_member_and_endpoints_only_for_members()
    {
        Assert.Throws<DomainException>(() => Configure(_d.Sql02));
        Assert.Throws<DomainException>(() => _d.Group.ConfigureFailover(new Dictionary<Guid, string> { [Guid.NewGuid()] = "x:1" }, [], Now));
    }

    [Fact, Trait("Req", "RF111")]
    public void Planned_switchover_makes_the_former_primary_a_secondary_with_its_inbox()
    {
        var oldPrimary = _d.PrimaryMemberId;
        var validation = FailoverValidator.Validate(_d.ValidRequest() with { Quorum = _d.Quorum(), Fencing = null, Planned = true });

        _d.Group.Promote(_d.SecondaryMemberId, validation, 1, Now, formerPrimaryShippingPath: "/ship/sql01");

        var former = _d.Group.Members.Single(m => m.Id == oldPrimary);
        Assert.Equal(MemberRole.Secondary, former.Role);
        Assert.Equal("/ship/sql01", former.ShippingPath);
        Assert.Equal(2, _d.Group.Generation);
    }

    [Fact, Trait("Req", "RF110")]
    public void Rebuild_turns_a_fenced_member_into_a_secondary()
    {
        var oldPrimary = _d.PrimaryMemberId;
        _d.Group.Promote(_d.SecondaryMemberId, FailoverValidator.Validate(_d.ValidRequest()), 1, Now);
        Assert.Throws<DomainException>(() => _d.Group.Rebuild(_d.SecondaryMemberId, "/ship/x", Now));

        _d.Group.Rebuild(oldPrimary, "/ship/sql01", Now);

        Assert.True(_d.Group.IsSecondary(oldPrimary));
        Assert.Equal("/ship/sql01", _d.Group.Members.Single(m => m.Id == oldPrimary).ShippingPath);
        _d.Group.Rebuild(oldPrimary, "/ship/sql01", Now); // idempotente
    }
}
