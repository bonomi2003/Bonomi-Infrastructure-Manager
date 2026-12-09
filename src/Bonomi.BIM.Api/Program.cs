using Bonomi.BIM.Api;
using Bonomi.BIM.Api.Endpoints;
using Bonomi.BIM.Infrastructure;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBimInfrastructure(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<BimExceptionHandler>();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"]);

var app = builder.Build();

app.UseExceptionHandler();
app.MapOpenApi();

// Health checks padronizados (seção 9): o banco afeta readiness, não liveness.
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new() { Predicate = c => c.Tags.Contains("ready") });
app.MapHealthChecks("/health/startup", new() { Predicate = _ => false });

var v1 = app.MapGroup("/api/v1");
v1.MapServerEndpoints();
v1.MapAgentEndpoints();
v1.MapDashboardEndpoints();

// Database:ApplyMigrations=true aplica as migrações do EF Core na inicialização (compose / desenvolvimento).
if (app.Configuration.GetValue("Database:ApplyMigrations", false))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<BimDbContext>().Database;
    if (db.IsRelational()) await db.MigrateAsync();
    else await db.EnsureCreatedAsync();
}

app.Run();

public partial class Program;
