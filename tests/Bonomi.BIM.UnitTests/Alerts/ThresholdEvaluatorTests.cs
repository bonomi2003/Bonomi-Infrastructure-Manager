using Bonomi.BIM.Domain.Alerts;

namespace Bonomi.BIM.UnitTests.Alerts;

[Trait("Module", "MOD-10")]
public class ThresholdEvaluatorTests
{
    private static readonly ThresholdRule Cpu = new("cpu.sustained", Warning: 75, Critical: 90, ConsecutiveSamples: 3);

    [Fact]
    public void Single_spike_does_not_alert()
        => Assert.Equal(AlertLevel.Normal, ThresholdEvaluator.Evaluate(Cpu, new double[] { 10, 20, 95 }));

    [Fact]
    public void Sustained_above_warning_alerts_warning()
        => Assert.Equal(AlertLevel.Warning, ThresholdEvaluator.Evaluate(Cpu, new double[] { 80, 76, 89 }));

    [Fact]
    public void Sustained_above_critical_alerts_critical()
        => Assert.Equal(AlertLevel.Critical, ThresholdEvaluator.Evaluate(Cpu, new double[] { 10, 91, 92, 95 }));

    [Fact]
    public void Not_enough_samples_is_normal()
        => Assert.Equal(AlertLevel.Normal, ThresholdEvaluator.Evaluate(Cpu, new double[] { 99, 99 }));

    [Fact]
    public void Invalid_rule_throws()
        => Assert.Throws<Bonomi.BIM.Domain.DomainException>(() => new ThresholdRule("x", 90, 75, 1));
}

[Trait("Req", "RF133")]
public class AlertDeduplicatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Same_level_for_same_resource_notifies_once()
    {
        var d = new AlertDeduplicator();
        Assert.Equal(AlertTransition.Raised, d.Observe("cpu", "APP-01", AlertLevel.Warning, Now));
        Assert.Equal(AlertTransition.None, d.Observe("cpu", "APP-01", AlertLevel.Warning, Now.AddSeconds(15)));
    }

    [Fact]
    public void Escalation_and_recovery_are_notified()
    {
        var d = new AlertDeduplicator();
        d.Observe("cpu", "APP-01", AlertLevel.Warning, Now);
        Assert.Equal(AlertTransition.Escalated, d.Observe("cpu", "APP-01", AlertLevel.Critical, Now));
        Assert.Equal(AlertTransition.Resolved, d.Observe("cpu", "APP-01", AlertLevel.Normal, Now));
        Assert.Equal(AlertTransition.None, d.Observe("cpu", "APP-01", AlertLevel.Normal, Now));
    }

    [Fact]
    public void Different_resources_are_independent()
    {
        var d = new AlertDeduplicator();
        d.Observe("cpu", "APP-01", AlertLevel.Warning, Now);
        Assert.Equal(AlertTransition.Raised, d.Observe("cpu", "APP-02", AlertLevel.Warning, Now));
    }
}
