using Microsoft.AspNetCore.DataProtection;
using Bonomi.BIM.Api;
using Bonomi.BIM.Api.Endpoints;
using Bonomi.BIM.Api.Grpc;
using Bonomi.BIM.Api.Realtime;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Api.Security;
using Bonomi.BIM.Infrastructure;
using Bonomi.BIM.Infrastructure.Identity;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBimInfrastructure(builder.Configuration);
builder.AddAgentGateway();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<BimExceptionHandler>();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"]);

// Chaves de proteção de dados (tokens bearer, cookies) fora do container, para um restart não derrubar sessões (SDD §14.8).
var keysDirectory = builder.Configuration["DataProtection:KeysDirectory"];
if (!string.IsNullOrWhiteSpace(keysDirectory))
    builder.Services.AddDataProtection()
        .SetApplicationName("Bonomi.BIM")
        .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory));

// Usuários: ASP.NET Core Identity com tokens bearer e TOTP (SDD §12.1).
builder.Services
    .AddIdentityApiEndpoints<BimUser>(o =>
    {
        o.User.RequireUniqueEmail = true;
        o.Password.RequiredLength = 12;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    })
    .AddRoles<IdentityRole<Guid>>()
    .AddEntityFrameworkStores<BimDbContext>()
    .AddSignInManager<BimSignInManager>()
    .AddClaimsPrincipalFactory<BimClaimsFactory>()
    .AddErrorDescriber<PortugueseIdentityErrors>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<Bonomi.BIM.Api.Endpoints.AccountContext>();
builder.Services.AddSingleton<UsedMfaCodes>();
builder.Services.AddScoped<Bonomi.BIM.Application.Failover.IOperatorMfa, OperatorMfa>();
builder.Services.Configure<Microsoft.AspNetCore.Authentication.BearerToken.BearerTokenOptions>(
    IdentityConstants.BearerScheme, o =>
    {
        o.BearerTokenExpiration = TimeSpan.FromMinutes(30);
        // WebSocket no navegador não envia cabeçalho: token na query apenas para os hubs (SDD §13.5).
        o.Events.OnMessageReceived = ctx =>
        {
            if (ctx.HttpContext.Request.Path.StartsWithSegments("/hubs")
                && ctx.Request.Query["access_token"].ToString() is { Length: > 0 } token)
                ctx.Token = token;
            return Task.CompletedTask;
        };
    });
builder.Services.AddBimAuthorization();
builder.AddBimHardening();
builder.Services.AddSignalR();
builder.Services.AddSingleton<IRealtimeNotifier, SignalRRealtimeNotifier>();
builder.Services.AddHostedService<Bonomi.BIM.Api.Endpoints.FailoverOrchestrator>();
if (builder.Configuration.GetValue("Monitoring:WorkersEnabled", true))
{
    builder.Services.AddHostedService<Bonomi.BIM.Api.Endpoints.MonitoringWorker>();
    builder.Services.AddHostedService<Bonomi.BIM.Api.Endpoints.AutomaticFailoverMonitor>();
}

var app = builder.Build();

app.UseBimHardening();
app.UseExceptionHandler();
app.UseBlockedIdentityRoutes();
app.UseAuthentication();
app.UseBimSessions();
app.UseAuthorization();
// Documentação OpenAPI (RNF020) só para usuários autenticados: o mapa da API não fica público (pentest, SDD §18.5).
app.MapOpenApi().RequireAuthorization();

// Health checks padronizados (seção 9): o banco afeta readiness, não liveness.
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new() { Predicate = c => c.Tags.Contains("ready") });
app.MapHealthChecks("/health/startup", new() { Predicate = _ => false });

var v1 = app.MapGroup("/api/v1");
v1.MapAuthEndpoints();
v1.MapUserEndpoints();
v1.MapAuditEndpoints();
v1.MapServerEndpoints();
v1.MapEnvironmentEndpoints();
v1.MapAgentEndpoints();
v1.MapDashboardEndpoints();
v1.MapDockerEndpoints();
v1.MapDatabaseEndpoints();
v1.MapSyncEndpoints();
v1.MapFailoverEndpoints();
v1.MapMonitoringEndpoints();
v1.MapAcronisEndpoints();
app.MapHub<DashboardHub>(DashboardHub.Path);
app.MapAgentGateway();
app.MapAgentPackageEndpoints();

using (var scope = app.Services.CreateScope())
{
    // Database:ApplyMigrations=true aplica as migrações do EF Core na inicialização (compose / desenvolvimento).
    if (app.Configuration.GetValue("Database:ApplyMigrations", false))
    {
        var db = scope.ServiceProvider.GetRequiredService<BimDbContext>().Database;
        if (db.IsRelational()) await db.MigrateAsync();
        else await db.EnsureCreatedAsync();
    }
    await IdentityBootstrap.RunAsync(scope.ServiceProvider, app.Configuration, app.Logger);
}

app.Run();

public partial class Program;
