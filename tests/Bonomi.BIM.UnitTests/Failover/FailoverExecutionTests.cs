using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Failover;

namespace Bonomi.BIM.UnitTests.Failover;

[Trait("Req", "RF112")]
public class FailoverExecutionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 15, 0, 0, TimeSpan.Zero);

    private static FailoverExecution NewExecution()
        => FailoverExecution.Start(Guid.NewGuid(), Guid.NewGuid(), baseGeneration: 1, requestedBy: Guid.NewGuid(), Now);

    [Fact]
    public void Steps_follow_the_specified_flow()
    {
        var e = NewExecution();
        Assert.Equal(new[]
        {
            FailoverStepType.ValidateConditions, FailoverStepType.FencePrimary, FailoverStepType.ApplyRemainingLogs,
            FailoverStepType.PromoteReplica, FailoverStepType.UpdateRouting, FailoverStepType.ValidateApplication,
            FailoverStepType.RecordResult
        }, e.Steps.Select(s => s.Type));
        Assert.Equal(FailoverStepType.ValidateConditions, e.NextStep);
    }

    [Fact]
    public void Steps_cannot_be_completed_out_of_order()
    {
        var e = NewExecution();
        Assert.Throws<DomainException>(() => e.CompleteStep(FailoverStepType.PromoteReplica, Now));
    }

    [Fact, Trait("Req", "CT024")]
    public void Resuming_after_promotion_continues_without_new_promotion()
    {
        var e = NewExecution();
        foreach (var step in new[] { FailoverStepType.ValidateConditions, FailoverStepType.FencePrimary,
                     FailoverStepType.ApplyRemainingLogs, FailoverStepType.PromoteReplica })
            e.CompleteStep(step, Now);

        // processo interrompido e retomado: repetir a conclusão é no-op
        e.CompleteStep(FailoverStepType.PromoteReplica, Now.AddMinutes(1));

        Assert.Equal(FailoverStepType.UpdateRouting, e.NextStep);
        Assert.Equal(1, e.Steps.Count(s => s.Type == FailoverStepType.PromoteReplica && s.Status == FailoverStepStatus.Completed));
        Assert.True(e.IsPromotionDone);
    }

    [Fact]
    public void Failing_a_step_blocks_the_execution()
    {
        var e = NewExecution();
        e.CompleteStep(FailoverStepType.ValidateConditions, Now);
        e.FailStep(FailoverStepType.FencePrimary, "API do provedor indisponível", Now);

        Assert.Equal(FailoverExecutionStatus.Blocked, e.Status);
        Assert.Throws<DomainException>(() => e.CompleteStep(FailoverStepType.ApplyRemainingLogs, Now));
    }

    [Fact]
    public void Completing_all_steps_succeeds_and_records_rto()
    {
        var e = NewExecution();
        foreach (var s in e.Steps.Select(s => s.Type).ToList())
            e.CompleteStep(s, Now.AddMinutes(3));

        Assert.Equal(FailoverExecutionStatus.Succeeded, e.Status);
        Assert.Equal(TimeSpan.FromMinutes(3), e.ObservedRto);
        Assert.Null(e.NextStep);
    }
}
