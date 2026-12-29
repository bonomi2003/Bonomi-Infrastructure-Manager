using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Failover;

namespace Bonomi.BIM.UnitTests.Failover;

[Trait("Req", "RF112")]
public class FailoverExecutionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 15, 0, 0, TimeSpan.Zero);
    private static readonly Guid Requester = Guid.NewGuid();

    private static FailoverExecution Requested(FailoverKind kind = FailoverKind.Failover)
        => FailoverExecution.Request(kind, Guid.NewGuid(), Guid.NewGuid(), baseGeneration: 1, Requester, "ana", Now,
            kind == FailoverKind.Failover ? new FencingDeclaration(FencingMethod.ProviderPowerOff, "VPS desligada no painel do provedor") : null,
            kind == FailoverKind.Failover ? null : "/ship/sql01");

    private static FailoverExecution NewExecution(FailoverKind kind = FailoverKind.Failover)
    {
        var e = Requested(kind);
        e.Approve(Guid.NewGuid(), "bruno", AccessRole.Approver, Now.AddMinutes(1));
        e.Begin(Now.AddMinutes(2));
        return e;
    }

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

    [Fact, Trait("Req", "RF110")]
    public void Rebuild_has_its_own_steps()
    {
        var e = NewExecution(FailoverKind.Rebuild);
        Assert.Equal(new[]
        {
            FailoverStepType.ValidateConditions, FailoverStepType.PreserveFormerPrimary, FailoverStepType.ReinitializeReplica,
            FailoverStepType.ValidateSynchronization, FailoverStepType.RecordResult
        }, e.Steps.Select(s => s.Type));
    }

    [Fact, Trait("Req", "RF106")]
    public void Unplanned_failover_requires_an_accepted_fencing_declaration_with_evidence()
    {
        Assert.Throws<DomainException>(() => FailoverExecution.Request(FailoverKind.Failover, Guid.NewGuid(), Guid.NewGuid(), 1, Requester, "ana", Now, null, null));
        Assert.Throws<DomainException>(() => FailoverExecution.Request(FailoverKind.Failover, Guid.NewGuid(), Guid.NewGuid(), 1, Requester, "ana", Now,
            new FencingDeclaration(FencingMethod.HeartbeatLoss, "parou de responder ao heartbeat"), null));
        Assert.Throws<DomainException>(() => FailoverExecution.Request(FailoverKind.Failover, Guid.NewGuid(), Guid.NewGuid(), 1, Requester, "ana", Now,
            new FencingDeclaration(FencingMethod.ProviderPowerOff, "ok"), null));
    }

    [Fact, Trait("Req", "RF111")]
    public void Planned_switchover_and_rebuild_need_the_shipping_path_of_the_server_that_becomes_secondary()
    {
        Assert.Throws<DomainException>(() => FailoverExecution.Request(FailoverKind.PlannedSwitchover, Guid.NewGuid(), Guid.NewGuid(), 1, Requester, "ana", Now, null, " "));
        Assert.Throws<DomainException>(() => FailoverExecution.Request(FailoverKind.Rebuild, Guid.NewGuid(), Guid.NewGuid(), 1, Requester, "ana", Now, null, null));
    }

    [Fact, Trait("Req", "RF103")]
    public void Requester_cannot_approve_their_own_request()
    {
        var e = Requested();
        Assert.Throws<DomainException>(() => e.Approve(Requester, "ana", AccessRole.SuperAdmin, Now));
        Assert.Equal(FailoverExecutionStatus.AwaitingApproval, e.Status);
    }

    [Fact, Trait("Req", "RF103")]
    public void Confirmed_single_operator_approves_their_own_request_but_still_needs_the_role()
    {
        var e = Requested();
        Assert.Throws<DomainException>(() => e.Approve(Requester, "ana", AccessRole.DatabaseAdmin, Now, singleOperatorConfirmed: true));
        e.Approve(Requester, "ana", AccessRole.SuperAdmin, Now, singleOperatorConfirmed: true);
        Assert.True(e.IsSelfApproved);
    }

    [Theory, Trait("Req", "RF103")]
    [InlineData(AccessRole.DatabaseAdmin)]
    [InlineData(AccessRole.InfrastructureAdmin)]
    [InlineData(AccessRole.Operator)]
    public void Only_approvers_or_superadmins_approve(AccessRole role)
    {
        var e = Requested();
        Assert.Throws<DomainException>(() => e.Approve(Guid.NewGuid(), "x", role, Now));
    }

    [Fact, Trait("Req", "RF103")]
    public void Execution_needs_an_unexpired_approval()
    {
        var e = Requested();
        Assert.Throws<DomainException>(() => e.Begin(Now));

        e.Approve(Guid.NewGuid(), "bruno", AccessRole.Approver, Now);
        Assert.Throws<DomainException>(() => e.Begin(Now + FailoverExecution.ApprovalValidity + TimeSpan.FromSeconds(1)));

        e.Begin(Now.AddMinutes(5));
        Assert.Equal(FailoverExecutionStatus.Running, e.Status);
        Assert.Equal(Now.AddMinutes(5), e.StartedAt);
        Assert.Equal(new FailoverApproval(e.ApprovedBy!.Value, AccessRole.Approver, Now, Now + FailoverExecution.ApprovalValidity, 1), e.Approval);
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
    public void Failing_a_step_blocks_and_retry_redoes_only_that_step()
    {
        var e = NewExecution();
        e.CompleteStep(FailoverStepType.ValidateConditions, Now);
        e.FailStep(FailoverStepType.FencePrimary, "API do provedor indisponível", Now);

        Assert.Equal(FailoverExecutionStatus.Blocked, e.Status);
        Assert.Throws<DomainException>(() => e.CompleteStep(FailoverStepType.ApplyRemainingLogs, Now));

        e.Retry(Now.AddMinutes(1));
        Assert.Equal(FailoverExecutionStatus.Running, e.Status);
        Assert.Equal(FailoverStepType.FencePrimary, e.NextStep);
        Assert.Equal(FailoverStepStatus.Completed, e.Steps[0].Status);
        Assert.Equal(1, e.Attempt(FailoverStepType.FencePrimary));
    }

    [Fact]
    public void Can_cancel_before_promotion_but_not_after()
    {
        var waiting = Requested();
        waiting.Cancel(Now);
        Assert.Equal(FailoverExecutionStatus.Cancelled, waiting.Status);

        var e = NewExecution();
        foreach (var step in new[] { FailoverStepType.ValidateConditions, FailoverStepType.FencePrimary,
                     FailoverStepType.ApplyRemainingLogs, FailoverStepType.PromoteReplica })
            e.CompleteStep(step, Now);
        e.FailStep(FailoverStepType.UpdateRouting, "falhou", Now);
        Assert.Throws<DomainException>(() => e.Cancel(Now));
    }

    [Fact, Trait("Req", "RF114")]
    public void Completing_all_steps_succeeds_and_records_rto_and_rpo()
    {
        var e = NewExecution();
        e.RecordRecoveryPoint(Now.AddSeconds(-40), primaryLastBackupAt: Now.AddSeconds(-10));
        foreach (var s in e.Steps.Select(s => s.Type).ToList())
            e.CompleteStep(s, Now.AddMinutes(5));

        Assert.Equal(FailoverExecutionStatus.Succeeded, e.Status);
        Assert.Equal(TimeSpan.FromMinutes(3), e.ObservedRto);
        Assert.Equal(30, e.ObservedRpoSeconds);
        Assert.Null(e.NextStep);
        Assert.False(e.IsActive);
    }

    [Fact, Trait("Req", "RF085")]
    public void Direct_shipping_switchover_and_rebuild_need_no_folder()
    {
        Assert.Null(FailoverExecution.Request(FailoverKind.PlannedSwitchover, Guid.NewGuid(), Guid.NewGuid(), 1, Requester, "ana", Now, null, null, directShipping: true).ShippingPath);
        Assert.Null(FailoverExecution.Request(FailoverKind.Rebuild, Guid.NewGuid(), Guid.NewGuid(), 1, Requester, "ana", Now, null, " ", directShipping: true).ShippingPath);
        Assert.Throws<DomainException>(() => FailoverExecution.Request(FailoverKind.Rebuild, Guid.NewGuid(), Guid.NewGuid(), 1, Requester, "ana", Now, null, " "));
    }
}
