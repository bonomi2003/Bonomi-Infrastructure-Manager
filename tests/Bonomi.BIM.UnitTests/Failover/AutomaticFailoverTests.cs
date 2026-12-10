using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.UnitTests.Failover;

/// <summary>Failover automático (RF102, SDD §22).</summary>
[Trait("Req", "RF102")]
public class AutomaticFailoverTests
{
    private static readonly DateTimeOffset Now = FailoverTestData.Now;
    private readonly Guid _sql01 = Guid.NewGuid(), _sql02 = Guid.NewGuid(), _sql03 = Guid.NewGuid(), _witness = Guid.NewGuid();
    private readonly ReplicationGroup _g;

    public AutomaticFailoverTests()
    {
        _g = ReplicationGroup.Create(new ReplicationGroupDefinition(Guid.NewGuid(), "SQL-FIADO-01", _sql01, [_sql02, _sql03], 30,
            new LagThresholds(60, 120), FailoverMode.Manual, ["FiadoDigital"],
            new Dictionary<Guid, string> { [_sql02] = "/ship/sql02", [_sql03] = "/ship/sql03" }), Now.AddDays(-1));
        _g.ConfigureFailover(new Dictionary<Guid, string> { [_sql01] = "sql01:1433", [_sql02] = "sql02:1433", [_sql03] = "sql03:1433" }, [_witness], Now.AddDays(-1));
        _g.EnableAutomaticFailover(new AutomaticFailoverPolicy(90, 300, 60, null), "dba@bonomi", Now.AddDays(-1));
    }

    private Guid Member(Guid server) => _g.MemberFor(server)!.Id;

    private List<QuorumVote> AllDown(int ageSeconds = 5) =>
        _g.VoterIds.Select(v => new QuorumVote(v, _g.PrimaryMemberId, true, Now.AddSeconds(-ageSeconds))).ToList();

    private AutomaticFailoverInput Input(List<QuorumVote>? votes = null, DateTimeOffset? lastContact = null, bool selfFenced = false,
        IReadOnlyList<CandidateReplica>? candidates = null, DateTimeOffset? lastFailover = null, bool maintenance = false, bool active = false,
        DateTimeOffset? primaryLastBackup = null)
        => new(_g, votes ?? AllDown(), lastContact ?? Now.AddMinutes(-5), selfFenced,
            candidates ?? [new(Member(_sql02), true, true, Now.AddSeconds(-40)), new(Member(_sql03), true, true, Now.AddSeconds(-20))],
            primaryLastBackup ?? Now.AddSeconds(-10), lastFailover, maintenance, active, Now);

    private void SuspectFor(int seconds) => _g.MarkSuspect(Now.AddSeconds(-seconds));

    [Fact]
    public void Policy_limits_are_validated()
    {
        Assert.Throws<DomainException>(() => new AutomaticFailoverPolicy(10, 300, 60, null).Validate());
        Assert.Throws<DomainException>(() => new AutomaticFailoverPolicy(90, -1, 60, null).Validate());
        Assert.Throws<DomainException>(() => new AutomaticFailoverPolicy(90, 300, 5, null).Validate());
        new AutomaticFailoverPolicy(30, 0, 10, null).Validate();
    }

    [Fact]
    public void Enabling_requires_a_witness_and_sql_endpoints()
    {
        var g = ReplicationGroup.Create(new ReplicationGroupDefinition(Guid.NewGuid(), "G", _sql01, [_sql02], 30, new LagThresholds(60, 120),
            FailoverMode.Manual, ["Db"], new Dictionary<Guid, string> { [_sql02] = "/ship" }), Now);
        Assert.Throws<DomainException>(() => g.EnableAutomaticFailover(new AutomaticFailoverPolicy(90, 300, 60, null), "x", Now));
        g.ConfigureFailover(new Dictionary<Guid, string> { [_sql01] = "sql01:1433", [_sql02] = "sql02:1433" }, [], Now);
        Assert.Throws<DomainException>(() => g.EnableAutomaticFailover(new AutomaticFailoverPolicy(90, 300, 60, null), "x", Now)); // sem testemunha
        g.ConfigureFailover(new Dictionary<Guid, string>(), [_witness], Now);
        g.EnableAutomaticFailover(new AutomaticFailoverPolicy(90, 300, 60, null), "dba", Now);
        Assert.Equal(FailoverMode.Automatic, g.FailoverMode);
        Assert.Equal("dba", g.AutomaticEnabledBy);
        Assert.Throws<DomainException>(() => g.EnableAutomaticFailover(new AutomaticFailoverPolicy(90, 300, 60, Guid.NewGuid()), "x", Now)); // alvo fora do grupo
        g.DisableAutomaticFailover(Now);
        Assert.Equal(FailoverMode.Manual, g.FailoverMode);
    }

    [Fact]
    public void Disabled_group_is_never_triggered()
    {
        _g.DisableAutomaticFailover(Now);
        Assert.Equal(AutomaticFailoverState.Disabled, AutomaticFailoverDecider.Decide(Input()).State);
    }

    [Fact]
    public void One_voter_seeing_the_primary_prevents_automatic_failover()
    {
        SuspectFor(300);
        var votes = AllDown();
        votes[1] = votes[1] with { PrimaryUnavailable = false };
        var d = AutomaticFailoverDecider.Decide(Input(votes));
        Assert.Equal(AutomaticFailoverState.Monitoring, d.State);
        Assert.False(d.Unanimous);
    }

    [Fact]
    public void Stale_or_missing_vote_is_not_unanimity()
    {
        SuspectFor(300);
        Assert.False(AutomaticFailoverDecider.Decide(Input(AllDown(ageSeconds: 120))).Unanimous);
        Assert.False(AutomaticFailoverDecider.Decide(Input(AllDown().Skip(1).ToList())).Unanimous);
    }

    [Fact]
    public void Waits_the_detection_time()
    {
        SuspectFor(30);
        var d = AutomaticFailoverDecider.Decide(Input());
        Assert.Equal(AutomaticFailoverState.Suspect, d.State);
        Assert.Equal(60, d.SecondsRemaining);
    }

    [Fact]
    public void Waits_the_lease_of_a_silent_primary_agent()
    {
        SuspectFor(300);
        var d = AutomaticFailoverDecider.Decide(Input(lastContact: Now.AddSeconds(-50)));
        Assert.Equal(AutomaticFailoverState.Suspect, d.State);
        Assert.Equal(70, d.SecondsRemaining); // 120 s de silêncio: 30 s de arrendamento do agente + 90 s de margem (laboratório, §22.8)
    }

    [Fact]
    public void Primary_agent_confirming_self_fence_skips_the_lease_wait()
    {
        SuspectFor(300);
        var d = AutomaticFailoverDecider.Decide(Input(lastContact: Now.AddSeconds(-2), selfFenced: true));
        Assert.Equal(AutomaticFailoverState.Triggered, d.State);
    }

    [Fact]
    public void Triggers_with_the_most_advanced_replica()
    {
        SuspectFor(300);
        var d = AutomaticFailoverDecider.Decide(Input());
        Assert.Equal(AutomaticFailoverState.Triggered, d.State);
        Assert.Equal(Member(_sql03), d.TargetMemberId);
        Assert.Empty(d.Reasons);
    }

    [Fact]
    public void Preferred_target_wins_when_eligible()
    {
        _g.EnableAutomaticFailover(new AutomaticFailoverPolicy(90, 300, 60, Member(_sql02)), "dba", Now);
        SuspectFor(300);
        Assert.Equal(Member(_sql02), AutomaticFailoverDecider.Decide(Input()).TargetMemberId);
    }

    [Fact]
    public void Replica_too_far_behind_or_broken_is_not_promoted()
    {
        SuspectFor(300);
        var d = AutomaticFailoverDecider.Decide(Input(candidates:
            [new(Member(_sql02), true, true, Now.AddMinutes(-20)), new(Member(_sql03), false, true, Now.AddSeconds(-5))]));
        Assert.Equal(AutomaticFailoverState.Blocked, d.State);
        Assert.Contains(d.Reasons, r => r.Contains("NoEligibleReplica"));
    }

    [Theory]
    [InlineData("maintenance")]
    [InlineData("active")]
    [InlineData("cooldown")]
    [InlineData("paused")]
    public void Blocking_conditions(string condition)
    {
        SuspectFor(300);
        if (condition == "paused") _g.Pause(Now);
        var d = AutomaticFailoverDecider.Decide(Input(maintenance: condition == "maintenance", active: condition == "active",
            lastFailover: condition == "cooldown" ? Now.AddMinutes(-30) : null));
        Assert.Equal(AutomaticFailoverState.Blocked, d.State);
        Assert.NotEmpty(d.Reasons);
    }

    [Fact]
    public void Known_blockers_show_even_while_the_primary_is_healthy()
    {
        // Sem isso a tela diria "Monitorando" logo depois de um failover, quando o automático não agiria (laboratório, SDD §22.7).
        var healthy = AllDown().Select(v => v with { PrimaryUnavailable = false }).ToList();
        var d = AutomaticFailoverDecider.Decide(Input(healthy, lastFailover: Now.AddMinutes(-5)));
        Assert.Equal(AutomaticFailoverState.Blocked, d.State);
        Assert.False(d.Unanimous);
        Assert.Contains("Cooldown", d.Reasons);
        Assert.Equal(AutomaticFailoverState.Monitoring, AutomaticFailoverDecider.Decide(Input(healthy)).State);
    }

    [Fact]
    public void Validator_accepts_lease_self_fence_only_when_automatic()
    {
        var quorum = new QuorumDecision(true, 4, 3, _g.PrimaryMemberId);
        var fence = new FencingProof(_g.PrimaryMemberId, FencingMethod.LeaseSelfFence, true, _g.Generation, Now);
        var auto = FailoverValidator.Validate(new FailoverRequest(_g, Member(_sql02), true, quorum, fence, null, Automatic: true, Now));
        Assert.True(auto.IsAllowed, string.Join(",", auto.Reasons));
        var manual = FailoverValidator.Validate(new FailoverRequest(_g, Member(_sql02), true, quorum, fence, null, Automatic: false, Now));
        Assert.Contains(FailoverBlockReason.FencingMethodNotAccepted, manual.Reasons);
    }

    [Fact]
    public void Suspicion_is_kept_and_cleared()
    {
        _g.MarkSuspect(Now);
        _g.MarkSuspect(Now.AddSeconds(30)); // mantém o primeiro instante
        Assert.Equal(Now, _g.SuspectedSince);
        _g.ClearSuspect();
        Assert.Null(_g.SuspectedSince);
    }

    [Fact]
    public void Automatic_operation_starts_running_without_approval()
    {
        var op = FailoverExecution.StartAutomatic(_g.Id, Member(_sql02), _g.Generation, "votos 4/4; primário calado há 95 s", Now);
        Assert.Equal(FailoverExecutionStatus.Running, op.Status);
        Assert.True(op.IsAutomatic);
        Assert.Equal(FencingMethod.LeaseSelfFence, op.FencingMethod);
        Assert.Equal(Now, op.StartedAt);
        Assert.Equal(FailoverStepType.ValidateConditions, op.NextStep);
        Assert.Throws<DomainException>(() => op.Approve(Guid.NewGuid(), "x", AccessRole.Approver, Now));
    }

    [Fact]
    public void Primary_self_fence_is_recorded_and_cleared_with_the_suspicion()
    {
        _g.MarkSuspect(Now);
        _g.RecordPrimarySelfFence(true, Now.AddSeconds(5));
        Assert.Equal(Now.AddSeconds(5), _g.PrimarySelfFencedAt);
        _g.RecordPrimarySelfFence(false, Now.AddSeconds(6));
        Assert.Null(_g.PrimarySelfFencedAt);
        _g.RecordPrimarySelfFence(true, Now.AddSeconds(7));
        _g.ClearSuspect();
        Assert.Null(_g.PrimarySelfFencedAt);
    }
}

