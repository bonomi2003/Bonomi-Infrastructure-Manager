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
        services.AddScoped<Bonomi.BIM.Application.Environments.IEnvironmentRepository, EnvironmentRepository>();
        services.AddScoped(sp => new Bonomi.BIM.Application.Environments.EnvironmentService(
            sp.GetRequiredService<Bonomi.BIM.Application.Environments.IEnvironmentRepository>(), sp.GetRequiredService<IAuditLog>(),
            sp.GetRequiredService<IClock>()));
        services.AddScoped(sp => new ServerService(
            sp.GetRequiredService<IServerRepository>(), sp.GetRequiredService<IAuditLog>(), sp.GetRequiredService<IClock>(),
            sp.GetService<Bonomi.BIM.Application.Agents.IAgentCertificateAuthority>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Agents.IAgentCommandRepository>(),
            sp.GetService<IRealtimeNotifier>(), sp.GetRequiredService<Bonomi.BIM.Application.Environments.EnvironmentService>(),
            sp.GetRequiredService<IServerUsage>()));
        services.AddScoped<IServerUsage, ServerUsage>();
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
        services.AddScoped(sp => new Bonomi.BIM.Application.Sync.SqlRoutingService(
            sp.GetRequiredService<IServerRepository>(), sp.GetRequiredService<Bonomi.BIM.Application.Sync.ISyncRepository>(),
            sp.GetRequiredService<IAuditLog>(), sp.GetRequiredService<IClock>(), sp.GetService<IRealtimeNotifier>()));
        services.AddScoped(sp => new Bonomi.BIM.Application.Failover.FailoverService(
            sp.GetRequiredService<IServerRepository>(), sp.GetRequiredService<Bonomi.BIM.Application.Databases.IDatabaseRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Sync.ISyncRepository>(), sp.GetRequiredService<Bonomi.BIM.Application.Failover.IFailoverRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Agents.IAgentCommandRepository>(), sp.GetRequiredService<IAuditLog>(),
            sp.GetRequiredService<IClock>(), sp.GetService<IRealtimeNotifier>(),
            sp.GetService<Bonomi.BIM.Application.Failover.IOperatorMfa>()));
        // Checkpoint assinado da auditoria (SDD §26, D36): chave e arquivo fora do Postgres.
        var auditDir = config["Audit:CheckpointDirectory"]
            ?? (config["DataProtection:KeysDirectory"] is { Length: > 0 } keys ? Path.Combine(keys, "audit") : Path.Combine(AppContext.BaseDirectory, "audit"));
        services.AddSingleton<Bonomi.BIM.Application.Audit.IAuditSigner>(_ => new Audit.EcdsaAuditSigner(auditDir));
        services.AddSingleton(new Audit.AuditCheckpointJournal(auditDir));
        services.AddScoped<Bonomi.BIM.Application.Audit.IAuditCheckpointStore, Audit.AuditCheckpointStore>();
        services.AddScoped<Bonomi.BIM.Application.Audit.AuditCheckpointService>();
        services.AddScoped<Bonomi.BIM.Application.Retention.IRetentionRepository, RetentionRepository>();
        var retention = config.GetSection("Retention").Get<Bonomi.BIM.Application.Retention.RetentionOptions>() ?? new();
        retention.Validate();
        services.AddSingleton(retention);
        services.AddScoped<Bonomi.BIM.Application.Retention.RetentionService>();
        services.AddScoped<Bonomi.BIM.Application.Monitoring.IApplicationRepository, ApplicationRepository>();
        services.AddScoped<Bonomi.BIM.Application.Monitoring.IAlertRepository, AlertRepository>();
        services.AddSingleton<Bonomi.BIM.Application.Monitoring.ISecretProtector, Monitoring.DataProtectionSecretProtector>();
        services.AddSingleton<Bonomi.BIM.Application.Monitoring.IHealthProbe>(sp => new Monitoring.HttpHealthProbe(
            sp.GetRequiredService<IClock>(), config.GetValue("Monitoring:AcceptInvalidCertificates", false),
            config.GetValue("Monitoring:AllowPrivateTargets", true)));
        services.AddHttpClient("notifications")
            .ConfigurePrimaryHttpMessageHandler(() => Monitoring.OutboundGuard.Handler(config.GetValue("Monitoring:AllowPrivateTargets", true)));
        services.AddSingleton<Bonomi.BIM.Application.Monitoring.INotificationSender>(sp =>
            new Monitoring.WebhookSender(sp.GetRequiredService<IHttpClientFactory>().CreateClient("notifications")));
        services.AddSingleton<Bonomi.BIM.Application.Monitoring.INotificationSender>(sp =>
            new Monitoring.TelegramSender(sp.GetRequiredService<IHttpClientFactory>().CreateClient("notifications")));
        services.AddSingleton<Bonomi.BIM.Application.Monitoring.INotificationSender>(sp =>
            new Monitoring.WhatsAppSender(sp.GetRequiredService<IHttpClientFactory>().CreateClient("notifications")));
        services.AddSingleton<Bonomi.BIM.Application.Monitoring.INotificationSender, Monitoring.SmtpSender>();
        services.AddScoped(sp => new Bonomi.BIM.Application.Monitoring.ApplicationService(
            sp.GetRequiredService<Bonomi.BIM.Application.Monitoring.IApplicationRepository>(), sp.GetRequiredService<IAuditLog>(),
            sp.GetRequiredService<IClock>(), sp.GetService<IRealtimeNotifier>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Environments.EnvironmentService>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Retention.RetentionOptions>()));
        services.AddScoped(sp => new Bonomi.BIM.Application.Monitoring.AlertService(
            sp.GetRequiredService<Bonomi.BIM.Application.Monitoring.IAlertRepository>(), sp.GetRequiredService<IServerRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Databases.IDatabaseRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Monitoring.IApplicationRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Sync.SyncService>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Monitoring.ApplicationService>(),
            sp.GetServices<Bonomi.BIM.Application.Monitoring.INotificationSender>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Monitoring.ISecretProtector>(), sp.GetRequiredService<IAuditLog>(),
            sp.GetRequiredService<IClock>(), sp.GetService<IRealtimeNotifier>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Agents.IAgentCommandRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Docker.IDockerRepository>(),
            sp.GetRequiredService<Bonomi.BIM.Application.Acronis.IAcronisRepository>()));

        // Acronis Cyber Protect Cloud (SDD §28): somente leitura, saída pela proteção contra SSRF (D43).
        services.AddScoped<Bonomi.BIM.Application.Acronis.IAcronisRepository, AcronisRepository>();
        services.AddHttpClient("acronis")
            .ConfigurePrimaryHttpMessageHandler(() => Monitoring.OutboundGuard.Handler(config.GetValue("Monitoring:AllowPrivateTargets", true)));
        services.AddSingleton<Bonomi.BIM.Application.Acronis.IAcronisClient>(sp =>
            new Acronis.AcronisHttpClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("acronis")));
        var acronisMinutes = config.GetValue("Acronis:SyncMinutes", 10);
        if (acronisMinutes is < 5 or > 60) throw new InvalidOperationException("Acronis:SyncMinutes deve ficar entre 5 e 60.");
        services.AddScoped(sp => new Bonomi.BIM.Application.Acronis.AcronisService(
            sp.GetRequiredService<Bonomi.BIM.Application.Acronis.IAcronisRepository>(), sp.GetRequiredService<Bonomi.BIM.Application.Acronis.IAcronisClient>(),
            sp.GetRequiredService<IServerRepository>(), sp.GetRequiredService<Bonomi.BIM.Application.Monitoring.ISecretProtector>(),
            sp.GetRequiredService<IAuditLog>(), sp.GetRequiredService<IClock>(), acronisMinutes));
        return services;
    }
}
