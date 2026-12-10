using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Retention;
using Bonomi.BIM.Domain.Audit;
using Bonomi.BIM.Domain.Servers;
using Bonomi.BIM.Infrastructure;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Retenção no PostgreSQL real (seção 23, SDD §18.2): consolida, apaga com ExecuteDelete e não toca na auditoria.</summary>
[Trait("Category", "PostgreSql")]
public sealed class RetentionPersistenceTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private ServiceProvider _sp = null!;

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

    private sealed class Clock(DateTimeOffset now) : IClock { public DateTimeOffset UtcNow => now; }

    [Fact, Trait("Req", "RNF016")]
    public async Task Consolidates_and_deletes_by_age_keeping_audit()
    {
        // Meio da hora: as amostras "X" e "X + 1 min" ficam na mesma hora (rodar às hh:59 separava em duas e falhava).
        var now = MetricRollup.HourOf(DateTimeOffset.UtcNow).AddMinutes(30);
        var server = Guid.NewGuid();
        await using (var scope = _sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BimDbContext>();
            foreach (var at in new[] { now.AddDays(-40), now.AddDays(-40).AddMinutes(1), now.AddHours(-2), now.AddHours(-2).AddMinutes(1) })
                db.ServerMetrics.Add(new ServerMetricSample(Guid.NewGuid(), server, at, 50, 60, 70, 0, 0));
            db.ServerMetricsHourly.Add(new ServerMetricHourly(server, MetricRollup.HourOf(now.AddDays(-400)), 1, 1, 1, 1, 1, 1, 1));
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<IAuditLog>().RecordAsync(
                new AuditRecord("ana", "teste", "server.create", "server/x", "Success", null, now.AddDays(-400)), default);
            await db.SaveChangesAsync();
        }

        await using (var scope = _sp.CreateAsyncScope())
        {
            var svc = new RetentionService(scope.ServiceProvider.GetRequiredService<IRetentionRepository>(), new Clock(now), new RetentionOptions());
            var r = await svc.RunAsync(default);
            Assert.Equal(2, r.DetailedMetricsDeleted);
            Assert.Equal(1, r.ConsolidatedMetricsDeleted);
            Assert.Equal(2, r.HoursConsolidated);
            // Segunda rodada não duplica.
            await svc.RunAsync(default);
        }

        await using (var scope = _sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BimDbContext>();
            Assert.Equal(2, await db.ServerMetrics.CountAsync());
            var hours = await db.ServerMetricsHourly.OrderBy(h => h.Hour).ToListAsync();
            Assert.Equal(2, hours.Count);
            Assert.All(hours, h => Assert.Equal(2, h.Samples));
            Assert.Equal(1, await db.AuditLogs.CountAsync());
        }
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        await _pg.DisposeAsync();
    }
}
