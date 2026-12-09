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
        services.AddSingleton<IClock, SystemClock>();
        services.AddScoped(sp => new ServerService(
            sp.GetRequiredService<IServerRepository>(), sp.GetRequiredService<IAuditLog>(), sp.GetRequiredService<IClock>(),
            sp.GetService<Bonomi.BIM.Application.Agents.IAgentCertificateAuthority>()));
        return services;
    }
}
