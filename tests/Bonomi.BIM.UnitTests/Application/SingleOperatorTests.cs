using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Failover;
using Bonomi.BIM.Contracts.Failover;
using Bonomi.BIM.Domain;

namespace Bonomi.BIM.UnitTests.Application;

/// <summary>Modo operador único (SDD §39): o solicitante aprova o próprio pedido com um código MFA.</summary>
public partial class FailoverServiceTests
{
    private static readonly Actor Solo = new("admin@bonomi", "10.0.0.9", Guid.NewGuid(), ["SuperAdmin"]);

    private sealed class FakeMfa : IOperatorMfa
    {
        public MfaConfirmation Next { get; set; } = MfaConfirmation.Confirmed;
        public List<(Guid User, string Code)> Calls { get; } = [];
        public Task<MfaConfirmation> ConfirmAsync(Guid userId, string code, CancellationToken ct)
        {
            Calls.Add((userId, code));
            return Task.FromResult(Next);
        }
    }

    private readonly FakeMfa _mfa = new();

    private async Task<FailoverDto> SoloRequestAsync(bool enabled = true)
    {
        await SetupAsync();
        _sut = new(_servers, _dbs, _sync, _failovers, _commands, _audit, _clock, _notifier, _mfa);
        if (enabled) await _sut.ConfigureSingleOperatorAsync(_group.Id, new SingleOperatorRequest(true, "111111"), Solo, default);
        _mfa.Calls.Clear();
        return await _sut.RequestFailoverAsync(new CreateFailoverRequest(_group.Id, _sql02.ServerId, true, null, null, "/ship/sql01"), Solo, default);
    }

    [Fact, Trait("Req", "RF103")]
    public async Task Single_operator_approves_and_executes_their_own_request_with_mfa()
    {
        var op = await SoloRequestAsync();

        var approved = await _sut.ApproveAsync(op.Id, Solo, default, "222222");

        Assert.Equal((Solo.UserId!.Value, "222222"), Assert.Single(_mfa.Calls));
        Assert.True(approved.SelfApproved);
        Assert.Equal(Solo.UserId, approved.RequestedById);
        Assert.Contains(_audit.Entries, e => e.Action == "failover.approve" && e.Result == "Success" && e.Details!.Contains("operador_unico=sim mfa=sim"));
        Assert.Equal("Running", (await _sut.ExecuteAsync(op.Id, Solo, default)).Status);
    }

    [Fact, Trait("Req", "RF103")]
    public async Task Mode_is_off_by_default_and_then_mfa_does_not_help()
    {
        var op = await SoloRequestAsync(enabled: false);
        await Assert.ThrowsAsync<DomainException>(() => _sut.ApproveAsync(op.Id, Solo, default, "222222"));
        Assert.Empty(_mfa.Calls);
    }

    [Theory, Trait("Req", "RF103")]
    [InlineData(MfaConfirmation.Invalid)]
    [InlineData(MfaConfirmation.AlreadyUsed)]
    [InlineData(MfaConfirmation.LockedOut)]
    [InlineData(MfaConfirmation.NotEnrolled)]
    public async Task Failed_mfa_refuses_and_audits(MfaConfirmation result)
    {
        var op = await SoloRequestAsync();
        _mfa.Next = result;
        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.ApproveAsync(op.Id, Solo, default, "000000"));
        Assert.Contains(_audit.Entries, e => e.Action == "failover.approve" && e.Result == "Failed");
        Assert.Null((await _sut.GetAsync(op.Id, default))!.ApprovedBy);
    }

    [Theory, Trait("Req", "RF103")]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Missing_code_is_refused_without_counting_as_an_attempt(string? code)
    {
        var op = await SoloRequestAsync();
        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.ApproveAsync(op.Id, Solo, default, code));
        Assert.Empty(_mfa.Calls);
    }

    [Fact, Trait("Req", "RF103")]
    public async Task Another_person_still_approves_without_a_code()
    {
        var op = await SoloRequestAsync();
        var approved = await _sut.ApproveAsync(op.Id, Approver, default);
        Assert.False(approved.SelfApproved);
        Assert.Empty(_mfa.Calls);
    }

    [Fact, Trait("Req", "RF103")]
    public async Task Turning_the_mode_off_after_a_self_approval_blocks_the_execution()
    {
        var op = await SoloRequestAsync();
        await _sut.ApproveAsync(op.Id, Solo, default, "222222");
        await _sut.ConfigureSingleOperatorAsync(_group.Id, new SingleOperatorRequest(false, null), Solo, default);
        await Assert.ThrowsAsync<DomainException>(() => _sut.ExecuteAsync(op.Id, Solo, default));
        Assert.Contains(_audit.Entries, e => e.Action == "failover.single-operator.disable");
    }

    [Fact, Trait("Req", "RF103")]
    public async Task Turning_the_mode_on_needs_mfa_and_is_published_in_the_group()
    {
        await SoloRequestAsync(enabled: false);
        _mfa.Next = MfaConfirmation.Invalid;
        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.ConfigureSingleOperatorAsync(_group.Id, new SingleOperatorRequest(true, "000000"), Solo, default));
        Assert.Null((await _syncService.GetGroupAsync(_group.Id, default))!.SingleOperatorEnabledAt);

        _mfa.Next = MfaConfirmation.Confirmed;
        await _sut.ConfigureSingleOperatorAsync(_group.Id, new SingleOperatorRequest(true, "111111"), Solo, default);
        var g = (await _syncService.GetGroupAsync(_group.Id, default))!;
        Assert.Equal(Solo.Name, g.SingleOperatorEnabledBy);
        Assert.Equal(_clock.UtcNow, g.SingleOperatorEnabledAt);
        Assert.Contains(_audit.Entries, e => e.Action == "failover.single-operator.enable" && e.Result == "Success");
    }
}
