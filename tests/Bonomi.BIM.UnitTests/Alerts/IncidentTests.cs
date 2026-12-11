using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Alerts;

namespace Bonomi.BIM.UnitTests.Alerts;

[Trait("Module", "MOD-10")]
public class AlertRuleTests
{
    [Fact, Trait("Req", "RF126"), Trait("Req", "RF127")]
    public void Lower_is_worse_rule_for_certificate_days()
    {
        var rule = AlertRule.Create("ssl.expiry", "Certificado SSL", warning: 30, critical: 7, samples: 1, lowerIsWorse: true);
        Assert.Equal(AlertLevel.Normal, rule.Evaluate([90]));
        Assert.Equal(AlertLevel.Warning, rule.Evaluate([20]));
        Assert.Equal(AlertLevel.Critical, rule.Evaluate([3]));
        Assert.Throws<DomainException>(() => AlertRule.Create("x", "x", warning: 7, critical: 30, samples: 1, lowerIsWorse: true));
    }

    [Fact]
    public void Disabled_rule_never_alerts_and_update_validates()
    {
        var rule = AlertRule.Create("cpu.sustained", "CPU", 75, 90, 4, false);
        rule.Update(80, 95, 2, enabled: false);
        Assert.Equal(AlertLevel.Normal, rule.Evaluate([99, 99]));
        Assert.Throws<DomainException>(() => rule.Update(95, 80, 2, true));
    }

    [Fact, Trait("Req", "RF126")]
    public void Defaults_follow_section_10_of_the_specification()
    {
        var d = AlertRule.Defaults().ToDictionary(r => r.Key);
        Assert.Equal((75d, 90d), (d["cpu.sustained"].Warning, d["cpu.sustained"].Critical));
        Assert.Equal((60d, 120d), (d["sync.lag"].Warning, d["sync.lag"].Critical));
        Assert.Equal((2d, 3d), (d["health.failures"].Warning, d["health.failures"].Critical));
        Assert.True(d["ssl.expiry"].LowerIsWorse);
        Assert.Equal((1d, 1d), (d["restore.test.failed"].Warning, d["restore.test.failed"].Critical)); // crítico na primeira falha (SDD §19.3)
        Assert.Equal((3d, 5d), (d["container.restart-loop"].Warning, d["container.restart-loop"].Critical)); // SDD §24, D23
        Assert.Equal((1d, 2d), (d["sqlserver.auto-close"].Warning, d["sqlserver.auto-close"].Critical)); // SDD §25, D27
        Assert.Equal((30d, 120d), (d["sqlserver.blocking"].Warning, d["sqlserver.blocking"].Critical)); // SDD §25, D28
        Assert.Equal(16, d.Count);
    }
}

[Trait("Module", "MOD-10")]
public class IncidentTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static AlertKey Cpu => new("cpu.sustained", "server/s1");
    private static AlertKey Disk => new("disk.used", "server/s1");

    private static Incident Open() => Incident.Open("server/s1", "SQL-01", Cpu, AlertLevel.Warning, "CPU em 80 %", T0);

    [Fact, Trait("Req", "RF134")]
    public void Opens_with_the_first_alert_and_its_severity()
    {
        var i = Open();
        Assert.Equal(IncidentStatus.Open, i.Status);
        Assert.Equal(AlertLevel.Warning, i.Severity);
        Assert.Equal("SQL-01: CPU em 80 %", i.Title);
        Assert.Single(i.Timeline, e => e.Kind == "opened");
    }

    [Fact, Trait("Req", "RF132")]
    public void Related_alerts_join_and_raise_severity()
    {
        var i = Open();
        var escalated = i.Observe(Disk, AlertLevel.Critical, "Disco em 93 %", T0.AddMinutes(1));
        Assert.True(escalated);
        Assert.Equal(AlertLevel.Critical, i.Severity);
        Assert.Equal(2, i.Alerts.Count(a => a.Active));
        Assert.False(i.Observe(Disk, AlertLevel.Critical, "Disco em 94 %", T0.AddMinutes(2))); // igual: sem novidade (RF133)
    }

    [Fact, Trait("Req", "RF132")]
    public void New_critical_alert_in_an_already_critical_incident_is_news() // SDD §33, D65
    {
        var i = Open();
        Assert.Equal(IncidentChange.Escalated, i.ObserveChange(Disk, AlertLevel.Critical, "Disco em 93 %", T0.AddMinutes(1)));
        var silence = new AlertKey("agent.silence", "server/1");
        Assert.Equal(IncidentChange.NewCriticalAlert, i.ObserveChange(silence, AlertLevel.Critical, "Agente sem comunicação há 70 s", T0.AddMinutes(2)));
        Assert.Equal(IncidentChange.None, i.ObserveChange(silence, AlertLevel.Critical, "Agente sem comunicação há 85 s", T0.AddMinutes(3)));
        // Volta ao normal e cai de novo: é notícia outra vez.
        Assert.Equal(IncidentChange.None, i.ObserveChange(silence, AlertLevel.Normal, "Agente comunicando", T0.AddMinutes(4)));
        Assert.Equal(IncidentChange.NewCriticalAlert, i.ObserveChange(silence, AlertLevel.Critical, "Agente sem comunicação há 61 s", T0.AddMinutes(5)));
        // Aviso novo num incidente crítico não notifica (evita ruído).
        Assert.Equal(IncidentChange.None, i.ObserveChange(new AlertKey("memory.used", "server/1"), AlertLevel.Warning, "Memória 85 %", T0.AddMinutes(6)));
    }

    [Fact, Trait("Req", "RF137")]
    public void Resolves_automatically_only_when_every_alert_is_normal()
    {
        var i = Open();
        i.Observe(Disk, AlertLevel.Warning, "Disco em 80 %", T0.AddMinutes(1));
        i.Observe(Cpu, AlertLevel.Normal, "CPU normal", T0.AddMinutes(2));
        Assert.Equal(IncidentStatus.Open, i.Status);
        i.Observe(Disk, AlertLevel.Normal, "Disco normal", T0.AddMinutes(5));
        Assert.Equal(IncidentStatus.Resolved, i.Status);
        Assert.True(i.AutoResolved);
        Assert.Equal(TimeSpan.FromMinutes(5), i.TimeToResolve);
    }

    [Fact, Trait("Req", "RF135"), Trait("Req", "RF136")]
    public void Acknowledge_assign_and_notes_go_to_the_timeline()
    {
        var i = Open();
        i.Acknowledge("dba@x", T0.AddMinutes(3));
        i.Assign("ops@x", "dba@x", T0.AddMinutes(4));
        i.AddNote("reiniciei o serviço", "ops@x", T0.AddMinutes(6));
        Assert.Equal(IncidentStatus.Acknowledged, i.Status);
        Assert.Equal("ops@x", i.Assignee);
        Assert.Equal(TimeSpan.FromMinutes(3), i.TimeToAcknowledge);
        Assert.Equal(["opened", "acknowledged", "assigned", "note"], i.Timeline.Select(e => e.Kind));
        Assert.Throws<DomainException>(() => i.AddNote(" ", "x", T0));
    }

    [Fact, Trait("Req", "RF137"), Trait("Req", "RF138")]
    public void Manual_resolution_requires_root_cause_and_closes_alerts()
    {
        var i = Open();
        Assert.Throws<DomainException>(() => i.Resolve("", "dba@x", T0.AddMinutes(10)));
        i.Resolve("Processo de relatório travado; reiniciado.", "dba@x", T0.AddMinutes(10));
        Assert.Equal(IncidentStatus.Resolved, i.Status);
        Assert.False(i.AutoResolved);
        Assert.Equal("Processo de relatório travado; reiniciado.", i.RootCause);
        Assert.All(i.Alerts, a => Assert.False(a.Active));
        Assert.Throws<DomainException>(() => i.Acknowledge("x", T0.AddMinutes(11)));
    }

    [Fact, Trait("Req", "RF138")]
    public void Report_contains_timeline_alerts_and_durations()
    {
        var i = Open();
        i.Acknowledge("dba@x", T0.AddMinutes(2));
        i.Resolve("disco cheio de logs antigos", "dba@x", T0.AddMinutes(30));
        var md = i.ToMarkdownReport();
        Assert.Contains("# SQL-01: CPU em 80 %", md);
        Assert.Contains("disco cheio de logs antigos", md);
        Assert.Contains("MTTA: 2 min", md);
        Assert.Contains("MTTR: 30 min", md);
        Assert.Contains("cpu.sustained", md);
    }

    [Fact, Trait("Req", "RF139")]
    public void Metrics_average_acknowledge_and_resolve_times()
    {
        var a = Open(); a.Acknowledge("x", T0.AddMinutes(2)); a.Resolve("causa", "x", T0.AddMinutes(10));
        var b = Open(); b.Acknowledge("x", T0.AddMinutes(4)); b.Resolve("causa", "x", T0.AddMinutes(20));
        var c = Open();
        var m = IncidentMetrics.From([a, b, c]);
        Assert.Equal(3, m.Total);
        Assert.Equal(1, m.Open);
        Assert.Equal(TimeSpan.FromMinutes(3), m.MeanTimeToAcknowledge);
        Assert.Equal(TimeSpan.FromMinutes(15), m.MeanTimeToResolve);
    }
}
