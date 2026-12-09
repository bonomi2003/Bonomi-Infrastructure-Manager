using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Domain.Audit;
using Bonomi.BIM.Infrastructure;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Bonomi.BIM.Api.Tests;

/// <summary>
/// Auditoria encadeada sob concorrência real no PostgreSQL (RNF012). Achado no teste ponta a ponta do sprint 5:
/// dois agentes se registrando ao mesmo tempo calculavam a mesma sequência e um deles recebia HTTP 500.
/// </summary>
[Trait("Category", "PostgreSql")]
public sealed class AuditConcurrencyTests : IAsyncLifetime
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
        _sp = new ServiceCollection().AddLogging().AddBimInfrastructure(config).BuildServiceProvider();
        await using var scope = _sp.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BimDbContext>().Database.MigrateAsync();
    }

    [Fact, Trait("Req", "RNF012")]
    public async Task Concurrent_audited_operations_keep_a_valid_chain()
    {
        const int writers = 24;
        await Task.WhenAll(Enumerable.Range(0, writers).Select(i => Task.Run(async () =>
        {
            await using var scope = _sp.CreateAsyncScope();
            var audit = scope.ServiceProvider.GetRequiredService<IAuditLog>();
            await audit.RecordAsync(new AuditRecord($"agent/{i}", "mtls", "agent.enroll", $"server/{i}", "Success", null, DateTimeOffset.UtcNow), default);
            await audit.RecordAsync(new AuditRecord($"agent/{i}", "mtls", "agent.heartbeat", $"server/{i}", "Success", null, DateTimeOffset.UtcNow), default);
            await scope.ServiceProvider.GetRequiredService<IServerRepository>().SaveChangesAsync(default);
        })));

        await using var read = _sp.CreateAsyncScope();
        var all = await read.ServiceProvider.GetRequiredService<BimDbContext>().AuditLogs.AsNoTracking().OrderBy(a => a.Sequence).ToListAsync();
        Assert.Equal(writers * 2, all.Count);
        Assert.True(AuditEntry.VerifyChain(all));
        Assert.Equal(Enumerable.Range(1, writers * 2).Select(i => (long)i), all.Select(a => a.Sequence));
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        await _pg.DisposeAsync();
    }
}
