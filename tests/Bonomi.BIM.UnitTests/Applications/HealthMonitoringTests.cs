using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Applications;

namespace Bonomi.BIM.UnitTests.Applications;

[Trait("Module", "MOD-09")]
public class HealthMonitoringTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static HealthCheckResult Up(int s, int ms = 50) => new(T0.AddSeconds(s), true, 200, ms, null, null);
    private static HealthCheckResult Down(int s, string error = "HTTP 500") => new(T0.AddSeconds(s), false, 500, 30, error, null);

    private static readonly HealthEndpointSettings Settings = new(SlowMs: 1000);

    [Fact]
    public void Without_results_the_endpoint_is_unknown()
        => Assert.Equal(EndpointHealth.Unknown, HealthEvaluator.Evaluate([], Settings, inMaintenance: false).Health);

    [Fact, Trait("Req", "RF117")]
    public void Counts_consecutive_failures_and_reports_down()
    {
        var s = HealthEvaluator.Evaluate([Up(0), Down(15), Down(30), Down(45)], Settings, false);
        Assert.Equal(EndpointHealth.Down, s.Health);
        Assert.Equal(3, s.ConsecutiveFailures);
        Assert.Equal("HTTP 500", s.LastError);
    }

    [Fact]
    public void One_success_resets_the_failures()
    {
        var s = HealthEvaluator.Evaluate([Down(0), Down(15), Up(30)], Settings, false);
        Assert.Equal(EndpointHealth.Healthy, s.Health);
        Assert.Equal(0, s.ConsecutiveFailures);
    }

    [Fact, Trait("Req", "RF125")]
    public void Three_slow_answers_in_a_row_mean_degraded()
    {
        Assert.Equal(EndpointHealth.Healthy, HealthEvaluator.Evaluate([Up(0, 1500), Up(15, 1500), Up(30, 200)], Settings, false).Health);
        Assert.Equal(EndpointHealth.Degraded, HealthEvaluator.Evaluate([Up(0, 1500), Up(15, 1500), Up(30, 1600)], Settings, false).Health);
    }

    [Fact, Trait("Req", "RF123")]
    public void Maintenance_overrides_everything()
        => Assert.Equal(EndpointHealth.Maintenance, HealthEvaluator.Evaluate([Down(0), Down(15), Down(30)], Settings, true).Health);

    [Fact, Trait("Req", "RF121")]
    public void Consecutive_failures_become_one_outage_with_start_end_and_cause()
    {
        var outages = HealthEvaluator.Outages([Up(0), Down(15, "timeout"), Down(30, "HTTP 503"), Up(45), Down(60)]);

        Assert.Equal(2, outages.Count);
        Assert.Equal(T0.AddSeconds(15), outages[0].StartedAt);
        Assert.Equal(T0.AddSeconds(45), outages[0].EndedAt);
        Assert.Equal("HTTP 503", outages[0].LastError);
        Assert.Null(outages[1].EndedAt);
    }

    [Fact, Trait("Req", "RF124")]
    public void Availability_counts_down_time_outside_maintenance()
    {
        // 0–60 s: up; 60–120 s: down; 120–180 s: down, mas em manutenção; 180–240 s: up.
        var results = new[] { Up(0), Down(60), Down(120), Up(180) };
        var maintenance = new[] { new MaintenanceWindow(Guid.NewGuid(), T0.AddSeconds(120), T0.AddSeconds(180), "deploy", "dba") };

        var a = HealthEvaluator.Availability(results, maintenance, T0, T0.AddSeconds(240));

        Assert.Equal(TimeSpan.FromSeconds(180), a.Observed);
        Assert.Equal(TimeSpan.FromSeconds(60), a.Down);
        Assert.Equal(66.67, a.Percent, 2);
    }

    [Fact]
    public void Availability_without_data_is_null()
        => Assert.Null(HealthEvaluator.Availability([], [], T0, T0.AddHours(1)).PercentOrNull);

    [Fact, Trait("Req", "RF115"), Trait("Req", "RF116")]
    public void Application_validates_endpoints_and_maintenance()
    {
        var app = MonitoredApplication.Create("Fiado Digital API", Guid.NewGuid(), "API principal", null, ["SQL LabDb"], T0);
        app.SetEndpoints([new HealthEndpointSpec(EndpointKind.Ready, "https://api.fiado.app/health/ready", 200, 5000, 1000, 15, null)], T0);
        Assert.Single(app.Endpoints);

        Assert.Throws<DomainException>(() => app.SetEndpoints([new HealthEndpointSpec(EndpointKind.Ready, "ftp://x", 200, 5000, 1000, 15, null)], T0));
        Assert.Throws<DomainException>(() => app.SetEndpoints([new HealthEndpointSpec(EndpointKind.Ready, "https://x/health", 200, 5000, 1000, 2, null)], T0));
        Assert.Throws<DomainException>(() => app.ScheduleMaintenance(T0.AddHours(2), T0.AddHours(1), "x", "dba", T0));

        app.ScheduleMaintenance(T0, T0.AddHours(1), "deploy", "dba", T0);
        Assert.True(app.InMaintenance(T0.AddMinutes(30)));
        Assert.False(app.InMaintenance(T0.AddMinutes(61)));
    }

    [Fact, Trait("Req", "RF120")]
    public void Application_health_is_the_worst_of_live_and_ready_and_ignores_dependencies()
    {
        Assert.Equal(EndpointHealth.Down, HealthEvaluator.Combine([(EndpointKind.Live, EndpointHealth.Healthy), (EndpointKind.Ready, EndpointHealth.Down)]));
        Assert.Equal(EndpointHealth.Healthy, HealthEvaluator.Combine([(EndpointKind.Ready, EndpointHealth.Healthy), (EndpointKind.Dependencies, EndpointHealth.Down)]));
        Assert.Equal(EndpointHealth.Degraded, HealthEvaluator.Combine([(EndpointKind.Live, EndpointHealth.Degraded), (EndpointKind.Ready, EndpointHealth.Healthy)]));
        Assert.Equal(EndpointHealth.Unknown, HealthEvaluator.Combine([]));
    }
}
