using Bonomi.BIM.Contracts.Failover;
using Bonomi.BIM.Domain;

namespace Bonomi.BIM.UnitTests.Application;

/// <summary>Ensaio guiado de failover pela aplicação (RF113, SDD §26, D32).</summary>
public partial class FailoverServiceTests
{
    [Fact, Trait("Req", "RF113")]
    public async Task Rehearsal_of_a_healthy_switchover_is_ready_and_changes_nothing()
    {
        await SetupAsync();
        var commandsBefore = _commands.Commands.Count;
        var generation = (await _syncService.GetGroupAsync(_group.Id, default))!.Generation;

        var r = await _sut.RehearseAsync(new RehearsalRequest(_group.Id, _sql02.ServerId, true), Dba, default);

        Assert.True(r.Ready, string.Join(",", r.Blockers));
        Assert.Equal(7, r.Steps.Count);
        Assert.All(r.Steps, s => Assert.Equal("Ok", s.Status));
        Assert.Equal("SQL-02", r.TargetServerName);
        Assert.Equal(60, r.EstimatedRtoSeconds);
        Assert.Contains("sem histórico", r.RtoBasis);
        Assert.Equal(commandsBefore, _commands.Commands.Count);
        Assert.Empty(_failovers.Operations);
        Assert.Equal(generation, (await _syncService.GetGroupAsync(_group.Id, default))!.Generation);
        var audit = Assert.Single(_audit.Entries, a => a.Action == "failover.rehearsal");
        Assert.Contains("pronto", audit.Details);
    }

    [Fact, Trait("Req", "RF113")]
    public async Task Rehearsal_of_a_failover_with_the_primary_up_warns_but_is_ready()
    {
        await SetupAsync();

        var r = await _sut.RehearseAsync(new RehearsalRequest(_group.Id, _sql02.ServerId, false), Dba, default);

        Assert.True(r.Ready, string.Join(",", r.Blockers));
        Assert.Equal("Warning", r.Steps.Single(s => s.Type == "FencePrimary").Status);
        Assert.False(r.Quorum.Reached);
    }

    [Fact, Trait("Req", "RF113")]
    public async Task Rehearsal_shows_what_would_block_today()
    {
        await SetupAsync();
        await ReplicaAsync(block: "falta o log 42");

        var r = await _sut.RehearseAsync(new RehearsalRequest(_group.Id, _sql02.ServerId, true), Dba, default);

        Assert.False(r.Ready);
        Assert.Contains("ReplicaChainBroken", r.Blockers);
        var step = r.Steps.Single(s => s.Type == "ValidateConditions");
        Assert.Equal("Blocked", step.Status);
        Assert.Contains("réplica", step.Explanation);
        Assert.Contains("bloqueado", Assert.Single(_audit.Entries, a => a.Action == "failover.rehearsal").Details);
    }

    [Fact, Trait("Req", "RF113")]
    public async Task Rehearsals_are_listed_newest_first_and_unknown_targets_are_refused()
    {
        await SetupAsync();
        await _sut.RehearseAsync(new RehearsalRequest(_group.Id, _sql02.ServerId, true), Dba, default);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await _sut.RehearseAsync(new RehearsalRequest(_group.Id, _sql02.ServerId, false), Dba, default);

        var list = await _sut.ListRehearsalsAsync(_group.Id, default);

        Assert.Equal([false, true], list.Select(x => x.Planned));
        Assert.All(list, x => Assert.Equal("dba@bonomi", x.RequestedBy));
        await Assert.ThrowsAsync<DomainException>(() => _sut.RehearseAsync(new RehearsalRequest(_group.Id, _witness.ServerId, true), Dba, default));
    }
}
