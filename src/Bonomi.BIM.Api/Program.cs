using Bonomi.BIM.Api;
using Bonomi.BIM.Api.Endpoints;
using Bonomi.BIM.Api.Grpc;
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
    .AddEntityFrameworkStores<BimDbContext>();
builder.Services.Configure<Microsoft.AspNetCore.Authentication.BearerToken.BearerTokenOptions>(
    IdentityConstants.BearerScheme, o => o.BearerTokenExpiration = TimeSpan.FromMinutes(30));
builder.Services.AddBimAuthorization();

var app = builder.Build();

app.UseExceptionHandler();
app.UseBlockedIdentityRoutes();
app.UseAuthentication();
app.UseAuthorization();
app.MapOpenApi();

// Health checks padronizados (seção 9): o banco afeta readiness, não liveness.
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new() { Predicate = c => c.Tags.Contains("ready") });
app.MapHealthChecks("/health/startup", new() { Predicate = _ => false });

var v1 = app.MapGroup("/api/v1");
v1.MapAuthEndpoints();
v1.MapUserEndpoints();
v1.MapAuditEndpoints();
v1.MapServerEndpoints();
v1.MapAgentEndpoints();
v1.MapDashboardEndpoints();
app.MapAgentGateway();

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
