using Bonomi.BIM.Domain.Failover;

namespace Bonomi.BIM.UnitTests.Failover;

/// <summary>Ensaio guiado de failover (RF113, SDD §26.3).</summary>
public sealed class FailoverRehearsalTests
{
    private static RehearsalFacts Facts(bool planned = true, string[]? reasons = null, string? shipping = "/ship/sql02", bool primaryOnline = true,
        int? loss = 10, int[]? rtos = null, string? writeEndpoint = "sql01:1433", string? sqlEndpoint = "sql02:1433")
        => new(planned, reasons ?? [], primaryOnline, shipping, writeEndpoint, sqlEndpoint, loss, rtos ?? [31, 38, 29]);

    private static RehearsalStep Step(RehearsalPlan p, FailoverStepType t) => p.Steps.Single(s => s.Type == t);

    [Fact]
    public void Healthy_planned_switchover_is_ready_with_the_execution_steps()
    {
        var p = FailoverRehearsal.Plan(Facts());

        Assert.True(p.Ready);
        Assert.Empty(p.Blockers);
        Assert.Equal([FailoverStepType.ValidateConditions, FailoverStepType.FencePrimary, FailoverStepType.ApplyRemainingLogs, FailoverStepType.PromoteReplica,
            FailoverStepType.UpdateRouting, FailoverStepType.ValidateApplication, FailoverStepType.RecordResult], p.Steps.Select(s => s.Type));
        Assert.All(p.Steps, s => Assert.Equal(RehearsalStatus.Ok, s.Status));
        Assert.All(p.Steps, s => Assert.False(string.IsNullOrWhiteSpace(s.Explanation)));
        Assert.Equal(31, p.EstimatedRtoSeconds);
        Assert.Equal(10, p.EstimatedLossSeconds);
    }

    [Theory]
    [InlineData("ReplicaChainBroken")]
    [InlineData("TargetAgentOffline")]
    [InlineData("TargetNotSecondary")]
    [InlineData("GroupBusy")]
    [InlineData("PrimaryOffline")]
    public void Real_blockers_block_the_validation_step(string reason)
    {
        var p = FailoverRehearsal.Plan(Facts(reasons: [reason]));

        Assert.False(p.Ready);
        Assert.Equal(RehearsalStatus.Blocked, Step(p, FailoverStepType.ValidateConditions).Status);
        Assert.Contains(reason, p.Blockers);
    }

    [Fact]
    public void Approval_is_never_a_blocker_in_a_rehearsal()
    {
        var p = FailoverRehearsal.Plan(Facts(reasons: ["ApprovalMissing"]));
        Assert.True(p.Ready);
    }

    [Fact]
    public void Planned_switchover_without_shipping_path_blocks_the_fence_step()
    {
        var p = FailoverRehearsal.Plan(Facts(shipping: null));

        Assert.False(p.Ready);
        Assert.Equal(RehearsalStatus.Blocked, Step(p, FailoverStepType.FencePrimary).Status);
        Assert.Contains("TargetShippingPathMissing", p.Blockers);
    }

    [Fact, Trait("Req", "RF085")]
    public void Planned_switchover_with_direct_shipping_does_not_need_a_folder()
    {
        // SDD §23: com envio direto (endpoint do agente do alvo) a troca planejada não usa pasta.
        var p = FailoverRehearsal.Plan(Facts(shipping: null) with { TargetDirectShipping = true });

        Assert.True(p.Ready);
        Assert.Equal(RehearsalStatus.Ok, Step(p, FailoverStepType.FencePrimary).Status);
        Assert.Contains("envio direto", Step(p, FailoverStepType.FencePrimary).Explanation);
        Assert.DoesNotContain("TargetShippingPathMissing", p.Blockers);
    }

    [Fact]
    public void Unplanned_with_primary_up_warns_about_quorum_and_fencing_without_blocking()
    {
        var p = FailoverRehearsal.Plan(Facts(planned: false, reasons: ["QuorumNotReached", "FencingNotConfirmed", "ApprovalMissing"], shipping: null));

        Assert.True(p.Ready);
        var fence = Step(p, FailoverStepType.FencePrimary);
        Assert.Equal(RehearsalStatus.Warning, fence.Status);
        Assert.Contains("quórum", fence.Explanation);
        Assert.Contains("isolamento", fence.Explanation);
    }

    [Fact]
    public void Unplanned_without_quorum_while_primary_is_down_blocks()
    {
        var p = FailoverRehearsal.Plan(Facts(planned: false, reasons: ["QuorumNotReached", "FencingNotConfirmed"], primaryOnline: false));

        Assert.False(p.Ready);
        Assert.Equal(RehearsalStatus.Blocked, Step(p, FailoverStepType.ValidateConditions).Status);
        Assert.Equal(["QuorumNotReached"], p.Blockers);
    }

    [Fact]
    public void Large_loss_missing_write_and_sql_endpoints_are_warnings()
    {
        var p = FailoverRehearsal.Plan(Facts(loss: 900, writeEndpoint: null, sqlEndpoint: null));

        Assert.True(p.Ready);
        Assert.Equal(RehearsalStatus.Warning, Step(p, FailoverStepType.ApplyRemainingLogs).Status);
        Assert.Contains("15 min", Step(p, FailoverStepType.ApplyRemainingLogs).Explanation);
        Assert.Equal(RehearsalStatus.Warning, Step(p, FailoverStepType.UpdateRouting).Status);
        Assert.Equal(RehearsalStatus.Warning, Step(p, FailoverStepType.ValidateApplication).Status);
    }

    [Theory]
    [InlineData(new int[0], 60, "sem histórico")]
    [InlineData(new[] { 40 }, 40, "1 operação")]
    [InlineData(new[] { 10, 50, 30, 20 }, 25, "4 operações")]
    [InlineData(new[] { 1, 2, 3, 4, 5, 900, 1000 }, 3, "5 operações")]
    public void Rto_is_the_median_of_the_last_five(int[] rtos, int expected, string basis)
    {
        var p = FailoverRehearsal.Plan(Facts(rtos: rtos));
        Assert.Equal(expected, p.EstimatedRtoSeconds);
        Assert.Contains(basis, p.RtoBasis);
    }
}
