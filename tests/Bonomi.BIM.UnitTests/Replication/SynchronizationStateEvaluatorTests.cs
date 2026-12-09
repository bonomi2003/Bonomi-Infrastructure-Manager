using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.UnitTests.Replication;

[Trait("Module", "MOD-07")]
public class SynchronizationStateEvaluatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 14, 40, 0, TimeSpan.Zero);
    private static readonly LagThresholds Limits = new(WarningSeconds: 60, CriticalSeconds: 120);

    private static SynchronizationSnapshot Snapshot(int lagSeconds = 10) => new(
        IsInitialized: true, IsPaused: false, FailoverInProgress: false, Rebuilding: false,
        SecondaryReachable: true, ChainIntact: true, HasUnrecoverableError: false,
        PendingFiles: 0, LastRestoredLogFinishedAt: Now.AddSeconds(-lagSeconds));

    [Theory, Trait("Req", "RF089")]
    [InlineData(12, SynchronizationState.Healthy)]
    [InlineData(60, SynchronizationState.Healthy)]
    [InlineData(61, SynchronizationState.Delayed)]
    [InlineData(121, SynchronizationState.Critical)]
    public void Lag_thresholds(int lag, SynchronizationState expected)
        => Assert.Equal(expected, SynchronizationStateEvaluator.Evaluate(Snapshot(lag), Limits, Now).State);

    [Fact]
    public void Reports_lag_seconds()
        => Assert.Equal(12, SynchronizationStateEvaluator.Evaluate(Snapshot(12), Limits, Now).LagSeconds);

    [Fact]
    public void Pending_files_within_limit_is_synchronizing()
        => Assert.Equal(SynchronizationState.Synchronizing,
            SynchronizationStateEvaluator.Evaluate(Snapshot(20) with { PendingFiles = 3 }, Limits, Now).State);

    [Fact, Trait("Req", "CT009")]
    public void Broken_chain_is_critical_even_with_small_lag()
        => Assert.Equal(SynchronizationState.Critical,
            SynchronizationStateEvaluator.Evaluate(Snapshot(5) with { ChainIntact = false }, Limits, Now).State);

    [Fact]
    public void Not_initialized_is_not_configured()
        => Assert.Equal(SynchronizationState.NotConfigured,
            SynchronizationStateEvaluator.Evaluate(Snapshot() with { IsInitialized = false, LastRestoredLogFinishedAt = null }, Limits, Now).State);

    [Fact, Trait("Req", "CT006")]
    public void Unreachable_secondary_is_disconnected()
        => Assert.Equal(SynchronizationState.Disconnected,
            SynchronizationStateEvaluator.Evaluate(Snapshot() with { SecondaryReachable = false }, Limits, Now).State);

    [Fact]
    public void Precedence_failover_over_paused_over_failed()
    {
        var s = Snapshot(500) with { IsPaused = true, HasUnrecoverableError = true, FailoverInProgress = true };
        Assert.Equal(SynchronizationState.FailoverInProgress, SynchronizationStateEvaluator.Evaluate(s, Limits, Now).State);
        Assert.Equal(SynchronizationState.Paused, SynchronizationStateEvaluator.Evaluate(s with { FailoverInProgress = false }, Limits, Now).State);
        Assert.Equal(SynchronizationState.Failed, SynchronizationStateEvaluator.Evaluate(s with { FailoverInProgress = false, IsPaused = false }, Limits, Now).State);
        Assert.Equal(SynchronizationState.Rebuilding, SynchronizationStateEvaluator.Evaluate(s with { FailoverInProgress = false, Rebuilding = true }, Limits, Now).State);
    }

    [Fact, Trait("Req", "RF096")]
    public void Thresholds_must_be_consistent()
    {
        Assert.Throws<Bonomi.BIM.Domain.DomainException>(() => new LagThresholds(120, 60));
        Assert.Throws<Bonomi.BIM.Domain.DomainException>(() => new LagThresholds(0, 60));
    }
}
