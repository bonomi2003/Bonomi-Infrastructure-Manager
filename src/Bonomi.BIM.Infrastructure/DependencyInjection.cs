using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Bonomi.BIM.Infrastructure;

public static class DependencyInjection
{
    /// <summary>
    /// Database:Provider = Postgres (padrão) | InMemory (testes).
    /// ConnectionStrings:Bim = connection string do PostgreSQL (via variável de ambiente ConnectionStrings__Bim).
    /// </summary>
    public static IServiceCollection AddBimInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        var provider = config["Database:Provider"] ?? "Postgres";
        services.AddDbContext<BimDbContext>(o =>
        {
            if (provider.Equals("InMemory", StringComparison.OrdinalIgnoreCase))
                o.UseInMemoryDatabase(config["Database:InMemoryName"] ?? "bim");
            else
                o.UseNpgsql(config.GetConnectionString("Bim")
                            ?? throw new InvalidOperationException("ConnectionStrings:Bim não configurada."));
        });

        services.AddScoped<IServerRepository, ServerRepository>();
        services.AddScoped<IAuditLog, AuditLog>();
        services.AddScoped<Bonomi.BIM.Application.Docker.IDockerRepository, DockerRepository>();
        services.AddScoped<Bonomi.BIM.Application.Agents.IAgentCommandRepository, AgentCommandRepository>();
        services.AddScoped<Bonomi.BIM.Application.Databases.IDatabaseRepository, DatabaseRepository>();
        services.AddScoped<Bonomi.BIM.Application.Sync.ISyncRepository, SyncRepository>();
        services.AddScoped<Bonomi.BIM.Application.Failover.IFailoverRepository, FailoverRepository>();
        services.AddSingleton<IClock, SystemClock>();
        services.AddScoped(sp => new ServerService(
            sp.GetRequiredService<IServerRepository>(), sp.GetRequiredService<IAuditLog>(), sp.GetRequiredService<IClock>(),
            sp.GetService<Bonomi.BIM.Application.Agents.IAgentCertificateAuthority>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Agents.IAgentCommandRepository>(),
            sp.GetService<IRealtimeNotifier>()));
        services.AddScoped(sp => new Bonomi.BIM.Application.Docker.DockerService(
            sp.GetRequiredService<IServerRepository>(), sp.GetRequiredService<Bonomi.BIM.Application.Docker.IDockerRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Agents.IAgentCommandRepository>(), sp.GetRequiredService<IAuditLog>(),
            sp.GetRequiredService<IClock>(), sp.GetService<IRealtimeNotifier>()));
        services.AddScoped(sp => new Bonomi.BIM.Application.Databases.DatabaseService(
            sp.GetRequiredService<IServerRepository>(), sp.GetRequiredService<Bonomi.BIM.Application.Databases.IDatabaseRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Agents.IAgentCommandRepository>(), sp.GetRequiredService<IAuditLog>(),
            sp.GetRequiredService<IClock>(), sp.GetService<IRealtimeNotifier>()));
        services.AddScoped(sp => new Bonomi.BIM.Application.Sync.SyncService(
            sp.GetRequiredService<IServerRepository>(), sp.GetRequiredService<Bonomi.BIM.Application.Databases.IDatabaseRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Sync.ISyncRepository>(), sp.GetRequiredService<Bonomi.BIM.Application.Agents.IAgentCommandRepository>(),
            sp.GetRequiredService<IAuditLog>(), sp.GetRequiredService<IClock>(), sp.GetService<IRealtimeNotifier>()));
        services.AddScoped(sp => new Bonomi.BIM.Application.Failover.FailoverService(
            sp.GetRequiredService<IServerRepository>(), sp.GetRequiredService<Bonomi.BIM.Application.Databases.IDatabaseRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Sync.ISyncRepository>(), sp.GetRequiredService<Bonomi.BIM.Application.Failover.IFailoverRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Agents.IAgentCommandRepository>(), sp.GetRequiredService<IAuditLog>(),
            sp.GetRequiredService<IClock>(), sp.GetService<IRealtimeNotifier>()));
        return services;
    }
}
