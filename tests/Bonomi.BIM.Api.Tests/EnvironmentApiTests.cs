using System.Net;
using System.Net.Http.Json;
using Bonomi.BIM.Contracts.Environments;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain.Environments;
using Bonomi.BIM.Domain.Servers;
using Bonomi.BIM.Infrastructure;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Projetos e ambientes pela API (SDD §19.1).</summary>
public class EnvironmentApiTests(BimApiFactory factory) : IClassFixture<BimApiFactory>
{
    [Fact]
    public async Task Default_environment_is_seeded_and_listed()
    {
        var admin = await factory.CreateAdminClientAsync();
        var envs = await admin.GetFromJsonAsync<List<EnvironmentDto>>("/api/v1/environments");
        Assert.Contains(envs!, e => e.Id == DefaultEnvironment.EnvironmentId && e.ProjectName == "Fiado Digital" && e.Kind == "Production");
    }

    [Fact, Trait("Req", "RF015")]
    public async Task Create_environment_then_register_server_in_it_and_refuse_unknown_one()
    {
        var admin = await factory.CreateAdminClientAsync();
        var project = await (await admin.PostAsJsonAsync("/api/v1/projects", new SaveProjectRequest($"Loja {Guid.NewGuid():N}", "Bonomi", null)))
            .Content.ReadFromJsonAsync<ProjectDto>();
        var created = await admin.PostAsJsonAsync("/api/v1/environments", new SaveEnvironmentRequest(project!.Id, "Homologação", "Staging", null));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var env = await created.Content.ReadFromJsonAsync<EnvironmentDto>();

        var ok = await admin.PostAsJsonAsync("/api/v1/servers", new CreateServerRequest("HML-01", null, "10.9.0.1", null, env!.Id, null, null, null));
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        var unknown = await admin.PostAsJsonAsync("/api/v1/servers", new CreateServerRequest("X-01", null, "10.9.0.2", null, Guid.NewGuid(), null, null, null));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/v1/environments/{env.Id}")).StatusCode);
        var listed = await admin.GetFromJsonAsync<List<EnvironmentDto>>("/api/v1/environments");
        Assert.Equal(1, listed!.Single(e => e.Id == env.Id).Servers);
    }

    [Fact, Trait("Req", "RNF005")]
    public async Task Viewer_reads_but_cannot_manage_environments()
    {
        var admin = await factory.CreateAdminClientAsync();
        var email = $"viewer-{Guid.NewGuid():N}@bim.test";
        await admin.PostAsJsonAsync("/api/v1/users", new Bonomi.BIM.Contracts.Users.CreateUserRequest(email, "V1ewer!Senha-Forte", ["Viewer"]));
        var viewer = await factory.CreateClientForAsync(email, "V1ewer!Senha-Forte");
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/v1/environments")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/projects", new SaveProjectRequest("X", null, null))).StatusCode);
    }
}

/// <summary>A migração cria um ambiente para cada id usado antes do cadastro existir (PostgreSQL real).</summary>
[Trait("Category", "PostgreSql")]
public sealed class EnvironmentMigrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:17-alpine").Build();
    public Task InitializeAsync() => _pg.StartAsync();
    public Task DisposeAsync() => _pg.DisposeAsync().AsTask();

    [Fact]
    public async Task Legacy_environment_ids_become_imported_environments()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "Postgres",
            ["ConnectionStrings:Bim"] = _pg.GetConnectionString(),
        }).Build();
        await using var sp = new ServiceCollection().AddLogging().AddDataProtection().Services.AddBimInfrastructure(config).BuildServiceProvider();
        var legacy = Guid.Parse("00000000-0000-0000-0000-0000000000aa");
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BimDbContext>();
            await db.GetService<IMigrator>().MigrateAsync("20261210023913_AddRetention");
            // SQL cru: o modelo atual tem colunas que ainda não existem neste ponto do histórico.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO servers ("Id","EnvironmentId","Name","Hostname","PrivateIp","InMaintenance","CreatedAt","UpdatedAt")
                VALUES ({Guid.NewGuid()}, {legacy}, 'OLD-01', 'old-01', '10.0.0.9', false, now(), now())
                """);
            await db.Database.MigrateAsync();
        }
        await using (var scope = sp.CreateAsyncScope())
        {
            var envs = await scope.ServiceProvider.GetRequiredService<BimDbContext>().Environments.ToListAsync();
            Assert.Contains(envs, e => e.Id == DefaultEnvironment.EnvironmentId);
            var imported = Assert.Single(envs, e => e.Id == legacy);
            Assert.StartsWith("Importado", imported.Name);
            Assert.Equal(DefaultEnvironment.ProjectId, imported.ProjectId);
        }
    }

    /// <summary>Produção já tem grupo de sincronização: as colunas novas não podem impedir a atualização (SDD §41).</summary>
    [Fact, Trait("Req", "RF108")]
    public async Task An_existing_group_starts_with_the_fixed_sql_address_off()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "Postgres",
            ["ConnectionStrings:Bim"] = _pg.GetConnectionString(),
        }).Build();
        await using var sp = new ServiceCollection().AddLogging().AddDataProtection().Services.AddBimInfrastructure(config).BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BimDbContext>();
        await db.GetService<IMigrator>().MigrateAsync("20261229084728_OperadorUnicoEContas");
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO replication_groups ("Id","EnvironmentId","Name","PrimaryMemberId","Generation","SynchronizationIntervalSeconds",
                "WarningLagSeconds","CriticalLagSeconds","FailoverMode","Status","CreatedAt","UpdatedAt","Databases","IsPaused","WitnessServerIds")
            VALUES ({id}, {Guid.NewGuid()}, 'FiadoDigital', {Guid.NewGuid()}, 1, 10, 120, 600, 'Manual', 'Healthy', now(), now(), ARRAY['FiadoDigital'], false, ARRAY[]::uuid[])
            """);
        await db.Database.MigrateAsync();
        Assert.False((await db.ReplicationGroups.SingleAsync(g => g.Id == id)).HasSqlRouting);
    }
}
