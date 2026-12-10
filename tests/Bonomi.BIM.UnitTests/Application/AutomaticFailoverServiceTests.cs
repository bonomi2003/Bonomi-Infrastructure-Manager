using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Contracts.Failover;
using Bonomi.BIM.Contracts.Sync;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.UnitTests.Application;

/// <summary>Failover automático pelo serviço (SDD §22).</summary>
public partial class FailoverServiceTests
{
    private static readonly AutomaticFailoverRequest AutoOn = new(true, 90, 300, 60, null);

    private async Task AutomaticAsync()
    {
        await SetupAsync();
        await _sut.ConfigureAutomaticAsync(_group.Id, AutoOn, Approver, default);
    }

    /// <summary>Primário calado (sem heartbeat) e secundário + testemunha votando "caiu", no instante atual.</summary>
    private async Task PrimarySilentAsync(int secondsAfterNow)
    {
        _clock.UtcNow = Now.AddSeconds(secondsAfterNow);
        Heartbeat(_sql02, _witness);
        await PrimaryDownAsync();
    }

    [Fact, Trait("Req", "RF102")]
    public async Task Enabling_is_audited_and_requires_a_witness()
    {
        await SetupAsync(witness: false);
        await Assert.ThrowsAsync<DomainException>(() => _sut.ConfigureAutomaticAsync(_group.Id, AutoOn, Approver, default));

        var (g, sql01) = (_sync.Groups.Single(), _sql01);
        await _sut.ConfigureAsync(_group.Id, new FailoverSettingsRequest([], [_witness.ServerId]), Dba, default);
        var dto = await _sut.ConfigureAutomaticAsync(_group.Id, AutoOn, Approver, default);
        Assert.True(dto.Enabled);
        Assert.Equal("aprovador@bonomi", dto.EnabledBy);
        Assert.Equal(FailoverMode.Automatic, g.FailoverMode);
        Assert.Contains(_audit.Entries, e => e.Action == "failover.automatic.enable");

        dto = await _sut.ConfigureAutomaticAsync(_group.Id, AutoOn with { Enabled = false }, Approver, default);
        Assert.False(dto.Enabled);
        Assert.Contains(_audit.Entries, e => e.Action == "failover.automatic.disable");
    }

    [Fact, Trait("Req", "RF102")]
    public async Task Healthy_primary_is_just_monitored()
    {
        await AutomaticAsync();
        var s = await _sut.EvaluateAutomaticAsync(_group.Id, default);
        Assert.Equal("Monitoring", s.State);
        Assert.Null(_sync.Groups.Single().SuspectedSince);
        Assert.Empty(_failovers.Operations);
    }

    [Fact, Trait("Req", "RF102")]
    public async Task Unanimity_marks_suspicion_and_asks_the_primary_to_fence_itself()
    {
        await AutomaticAsync();
        await PrimarySilentAsync(35);
        var s = await _sut.EvaluateAutomaticAsync(_group.Id, default);

        Assert.Equal("Suspect", s.State);
        Assert.Equal(90, s.SecondsRemaining);
        var p = Assert.Single(await _syncService.GetAssignmentsAsync(_sql01.AgentId, _sql01.Thumb, default));
        Assert.True(p.Automatic);
        Assert.True(p.FenceRequested);
        Assert.Equal(["sql02:1433"], p.PeerEndpoints);
        Assert.Contains(_audit.Entries, e => e.Action == "failover.automatic.suspect");
        Assert.Empty(_failovers.Operations);
    }

    [Fact, Trait("Req", "RF102")]
    public async Task Short_outage_clears_the_suspicion_without_failover()
    {
        await AutomaticAsync();
        await PrimarySilentAsync(35);
        await _sut.EvaluateAutomaticAsync(_group.Id, default);

        _clock.UtcNow = Now.AddSeconds(50);
        Heartbeat(_sql01, _sql02, _witness);
        await ProbeAsync(_sql02, false);
        await ProbeAsync(_witness, false);
        var s = await _sut.EvaluateAutomaticAsync(_group.Id, default);

        Assert.Equal("Monitoring", s.State);
        Assert.Null(_sync.Groups.Single().SuspectedSince);
        Assert.False(Assert.Single(await _syncService.GetAssignmentsAsync(_sql01.AgentId, _sql01.Thumb, default)).FenceRequested);
        Assert.Contains(_audit.Entries, e => e.Action == "failover.automatic.cleared");
        Assert.Empty(_failovers.Operations);
    }

    [Fact, Trait("Req", "RF102")]
    public async Task After_detection_and_lease_the_failover_runs_alone_and_the_group_returns_to_manual()
    {
        await AutomaticAsync();
        await PrimarySilentAsync(35);
        await _sut.EvaluateAutomaticAsync(_group.Id, default);
        await PrimarySilentAsync(35 + 91);
        await ReplicaAsync();
        var s = await _sut.EvaluateAutomaticAsync(_group.Id, default);

        Assert.Equal("Triggered", s.State);
        var op = Assert.Single(_failovers.Operations);
        Assert.True(op.IsAutomatic);
        Assert.Equal(FailoverExecutionStatus.Running, op.Status);
        Assert.Contains(_audit.Entries, e => e.Action == "failover.automatic.started");

        await _sut.AdvanceAsync(op.Id, default);
        Assert.Equal(FailoverStepType.ApplyRemainingLogs, op.NextStep); // condições validadas sem aprovação humana
        Finish(Command(AgentCommandType.RestoreLog), """{"LabDb":{"lsn":"950","recoveryPoint":"2026-12-09T11:59:35+00:00"}}""");
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.PromoteReplica));
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.ValidatePrimary), "LabDb ONLINE READ_WRITE");
        await _sut.AdvanceAsync(op.Id, default);

        Assert.Equal(FailoverExecutionStatus.Succeeded, op.Status);
        var g = _sync.Groups.Single();
        Assert.Equal(MemberRole.Primary, g.MemberFor(_sql02.ServerId)!.Role);
        Assert.Equal(FailoverMode.Manual, g.FailoverMode); // sem pingue-pongue
        Assert.Null(g.SuspectedSince);
        Assert.Equal("bim/automatico", (await _sut.GetAsync(op.Id, default))!.RequestedBy);
    }

    [Fact, Trait("Req", "RF102")]
    public async Task Confirmed_self_fence_does_not_wait_for_the_lease()
    {
        await AutomaticAsync();
        await _sut.ConfigureAutomaticAsync(_group.Id, AutoOn with { DetectionSeconds = 30 }, Approver, default);
        // Agente do primário vivo, SQL parado: ele mesmo vota e confirma o isolamento.
        _clock.UtcNow = Now.AddSeconds(5);
        Heartbeat(_sql01, _sql02, _witness);
        await _syncService.ReportStatusAsync(_sql01.AgentId, _sql01.Thumb, new SyncStatusReport(_group.Id, [], [], SqlReachable: false), default);
        await PrimaryDownAsync();
        await _sut.EvaluateAutomaticAsync(_group.Id, default);

        _clock.UtcNow = Now.AddSeconds(40);
        Heartbeat(_sql01, _sql02, _witness);
        await _syncService.ReportStatusAsync(_sql01.AgentId, _sql01.Thumb, new SyncStatusReport(_group.Id, [], [], SqlReachable: false, SelfFenced: true), default);
        await PrimaryDownAsync();
        await ReplicaAsync();
        var s = await _sut.EvaluateAutomaticAsync(_group.Id, default);

        Assert.Equal("Triggered", s.State);
        Assert.Single(_failovers.Operations);
    }

    [Fact, Trait("Req", "RF102")]
    public async Task Blocked_decision_is_audited_once()
    {
        await AutomaticAsync();
        await PrimarySilentAsync(35);
        await ReplicaAsync(block: ReplicaBlockReasons.MissingLog);
        var s = await _sut.EvaluateAutomaticAsync(_group.Id, default);
        await _sut.EvaluateAutomaticAsync(_group.Id, default);

        Assert.Equal("Blocked", s.State);
        Assert.NotEmpty(s.Reasons);
        Assert.Single(_audit.Entries, e => e.Action == "failover.automatic.blocked");
        Assert.Empty(_failovers.Operations);
    }
}
