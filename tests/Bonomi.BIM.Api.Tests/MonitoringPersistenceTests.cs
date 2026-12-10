using Bonomi.BIM.Application.Monitoring;
using Bonomi.BIM.Domain.Alerts;
using Bonomi.BIM.Domain.Applications;
using Bonomi.BIM.Infrastructure;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Mapeamento EF das tabelas do sprint 7 no PostgreSQL real (migração AddMonitoring).</summary>
[Trait("Category", "PostgreSql")]
public sealed class MonitoringPersistenceTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private ServiceProvider _sp = null!;
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "Postgres",
            ["ConnectionStrings:Bim"] = _pg.GetConnectionString(),
        }).Build();
        _sp = new ServiceCollection().AddLogging().AddDataProtection().Services.AddBimInfrastructure(config).BuildServiceProvider();
        await using var scope = _sp.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BimDbContext>().Database.MigrateAsync();
    }

    private async Task<T> InScope<T>(Func<IServiceProvider, Task<T>> f)
    {
        await using var scope = _sp.CreateAsyncScope();
        return await f(scope.ServiceProvider);
    }

    [Fact]
    public async Task Application_with_endpoints_maintenance_and_results_round_trips()
    {
        var id = await InScope(async sp =>
        {
            var repo = sp.GetRequiredService<IApplicationRepository>();
            var app = MonitoredApplication.Create("ERP", Guid.NewGuid(), "ERP web", null, ["LabDb"], T0);
            app.SetEndpoints([
                new HealthEndpointSpec(EndpointKind.Live, "http://erp/health/live", 200, 2000, 800, 15, null),
                new HealthEndpointSpec(EndpointKind.Dependencies, "http://erp/health/dependencies", 200, 5000, 2000, 60, "Authorization: Bearer x"),
            ], T0);
            app.ScheduleMaintenance(T0.AddHours(1), T0.AddHours(2), "Deploy", "admin", T0);
            await repo.AddAsync(app, default);
            await repo.SaveChangesAsync(default);
            for (var i = 0; i < 3; i++)
                await repo.AddResultAsync(new StoredHealthCheck(Guid.NewGuid(), app.Id, app.Endpoints[0].Id,
                    new HealthCheckResult(T0.AddSeconds(i * 15), i != 1, i != 1 ? 200 : 503, 40 + i, null, T0.AddDays(30))), default);
            await repo.SaveChangesAsync(default);
            return app.Id;
        });

        await InScope(async sp =>
        {
            var repo = sp.GetRequiredService<IApplicationRepository>();
            var app = (await repo.GetAsync(id, default))!;
            Assert.Equal(2, app.Endpoints.Count);
            Assert.Equal(["LabDb"], app.Dependencies);
            Assert.Equal("Authorization: Bearer x", app.Endpoints.Single(e => e.Kind == EndpointKind.Dependencies).AuthHeader);
            Assert.Single(app.Maintenance);
            var results = await repo.ListResultsAsync(app.Endpoints.Single(e => e.Kind == EndpointKind.Live).Id, T0.AddMinutes(-1), 10, default);
            Assert.Equal([true, false, true], results.Select(r => r.Up));
            Assert.Equal(T0.AddDays(30), results[0].CertificateExpiresAt);

            // Atualiza: mantém o Live, troca o segundo; encerra a manutenção.
            app.SetEndpoints([new HealthEndpointSpec(EndpointKind.Live, "http://erp/health/live", 200, 3000, 800, 15, null),
                              new HealthEndpointSpec(EndpointKind.Ready, "http://erp/health/ready", 200, 2000, 800, 15, null)], T0);
            app.EndMaintenance(app.Maintenance[0].Id, T0.AddMinutes(90));
            await repo.SaveChangesAsync(default);
            return 0;
        });

        await InScope(async sp =>
        {
            var app = (await sp.GetRequiredService<IApplicationRepository>().GetAsync(id, default))!;
            Assert.Equal([EndpointKind.Live, EndpointKind.Ready], app.Endpoints.Select(e => e.Kind).OrderBy(k => k));
            Assert.Equal(3000, app.Endpoints.Single(e => e.Kind == EndpointKind.Live).TimeoutMs);
            Assert.Equal(T0.AddMinutes(90), app.Maintenance[0].EndsAt);
            Assert.Equal(3, await sp.GetRequiredService<IApplicationRepository>().DeleteResultsBeforeAsync(T0.AddHours(1), default));
            return 0;
        });
    }

    [Fact]
    public async Task Incidents_states_channels_and_deliveries_round_trip()
    {
        var key = new AlertKey("cpu.sustained", "server/1");
        var incidentId = await InScope(async sp =>
        {
            var repo = sp.GetRequiredService<IAlertRepository>();
            foreach (var r in AlertRule.Defaults()) await repo.AddRuleAsync(r, default);
            var state = AlertState.Create(key, "server/1", "SQL-01", T0);
            state.AddSample(91); state.AddSample(93);
            await repo.AddStateAsync(state, default);
            var a = Incident.Open("server/1", "SQL-01", key, AlertLevel.Warning, "CPU 80%", T0);
            var b = Incident.Open("server/2", "SQL-02", new AlertKey("disk.used", "server/2/C"), AlertLevel.Critical, "Disco 95%", T0);
            await repo.AddIncidentAsync(a, default);
            await repo.AddIncidentAsync(b, default);
            var channel = NotificationChannel.Create(NotificationChannelKind.Webhook, T0);
            channel.Configure(true, new Dictionary<string, string> { ["url"] = "https://hooks.example/bim" }, "cifrado", T0);
            await repo.AddChannelAsync(channel, default);
            await repo.AddDeliveryAsync(NotificationDelivery.Create(a.Id, NotificationChannelKind.Webhook, NotificationEvent.Opened, "s", "b", "{}", T0), default);
            await repo.SaveChangesAsync(default);
            Assert.Equal([1L, 2L], new[] { a.Number, b.Number }.Order());
            return a.Id;
        });

        await InScope(async sp =>
        {
            var repo = sp.GetRequiredService<IAlertRepository>();
            Assert.Equal(AlertRule.Defaults().Count(), (await repo.ListRulesAsync(default)).Count);
            var state = Assert.Single(await repo.ListStatesAsync(default));
            Assert.Equal([91.0, 93.0], state.Samples);
            var inc = (await repo.GetOpenIncidentAsync("server/1", default))!;
            Assert.Equal(incidentId, inc.Id);
            inc.Observe(new AlertKey("memory.used", "server/1"), AlertLevel.Critical, "Memória 97%", T0.AddMinutes(1));
            inc.Acknowledge("operador", T0.AddMinutes(2));
            inc.AddNote("Investigando", "operador", T0.AddMinutes(3));
            var channel = Assert.Single(await repo.ListChannelsAsync(default));
            Assert.Equal("https://hooks.example/bim", channel.Settings["url"]);
            channel.Configure(true, new Dictionary<string, string> { ["url"] = "https://hooks.example/v2" }, null, T0.AddMinutes(4));
            var due = Assert.Single(await repo.ListDueDeliveriesAsync(T0.AddSeconds(1), 10, default));
            due.Failed("timeout", T0.AddSeconds(1));
            await repo.SaveChangesAsync(default);
            return 0;
        });

        await InScope(async sp =>
        {
            var repo = sp.GetRequiredService<IAlertRepository>();
            var inc = (await repo.GetIncidentAsync(incidentId, default))!;
            Assert.Equal(2, inc.Alerts.Count);
            Assert.Equal(AlertLevel.Critical, inc.Severity);
            Assert.Equal(IncidentStatus.Acknowledged, inc.Status);
            Assert.Contains(inc.Timeline, e => e.Text == "Investigando");
            Assert.Equal("https://hooks.example/v2", (await repo.ListChannelsAsync(default))[0].Settings["url"]);
            Assert.Empty(await repo.ListDueDeliveriesAsync(T0.AddSeconds(2), 10, default));
            Assert.Single(await repo.ListDueDeliveriesAsync(T0.AddMinutes(1), 10, default));
            Assert.Equal(2, (await repo.ListIncidentsAsync(open: true, since: null, take: 10, default)).Count);
            return 0;
        });
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        await _pg.DisposeAsync();
    }
}
