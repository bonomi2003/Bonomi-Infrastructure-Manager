using Bonomi.BIM.Api.Security;
using Bonomi.BIM.Application.Failover;
using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Application.Sync;
using Bonomi.BIM.Contracts.Failover;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Api.Endpoints;

/// <summary>Failover, troca planejada e reconstrução (seção 15 da especificação, SDD §16.9).</summary>
internal static class FailoverEndpoints
{
    public static void MapFailoverEndpoints(this RouteGroupBuilder v1)
    {
        var groups = v1.MapGroup("/sync-groups").WithTags("Failover");
        groups.MapPut("/{id:guid}/failover-settings", async (Guid id, FailoverSettingsRequest req, FailoverService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.ConfigureAsync(id, req, http.ToActor(), ct);
            return Results.NoContent();
        }).RequireAuthorization(Permissions.SyncManage);
        // Failover automático (SDD §22.2): ligar é pré-aprovar, por isso exige também failover.approve.
        groups.MapGet("/{id:guid}/automatic-failover", async (Guid id, FailoverService svc, CancellationToken ct) => Results.Ok(await svc.GetAutomaticAsync(id, ct)))
            .RequireAuthorization(Permissions.ServersRead);
        groups.MapPut("/{id:guid}/automatic-failover", async (Guid id, AutomaticFailoverRequest req, FailoverService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.ConfigureAutomaticAsync(id, req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.SyncManage, Permissions.FailoverApprove);
        // Modo operador único (SDD §39): afrouxa os quatro olhos, por isso exige failover.approve e MFA para ligar.
        groups.MapPut("/{id:guid}/single-operator", async (Guid id, SingleOperatorRequest req, FailoverService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.ConfigureSingleOperatorAsync(id, req, http.ToActor(), ct);
            return Results.NoContent();
        }).RequireAuthorization(Permissions.SyncManage, Permissions.FailoverApprove);
        // Endereço SQL fixo das aplicações (SDD §41).
        groups.MapGet("/{id:guid}/sql-routing", async (Guid id, SqlRoutingService svc, CancellationToken ct) => Results.Ok(await svc.GetAsync(id, ct)))
            .RequireAuthorization(Permissions.ServersRead);
        groups.MapPut("/{id:guid}/sql-routing", async (Guid id, SqlRoutingRequest req, SqlRoutingService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.ConfigureAsync(id, req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.SyncManage);
        groups.MapGet("/{id:guid}/quorum", async (Guid id, FailoverService svc, CancellationToken ct) => Results.Ok(await svc.GetQuorumAsync(id, ct)))
            .RequireAuthorization(Permissions.ServersRead);

        var f = v1.MapGroup("/failovers").WithTags("Failover");
        // Ensaio guiado (RF113, SDD §26): não muda nada.
        f.MapPost("/rehearsals", async (RehearsalRequest req, FailoverService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.RehearseAsync(req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.FailoverRequest);
        f.MapGet("/rehearsals", async (Guid? groupId, FailoverService svc, CancellationToken ct) => Results.Ok(await svc.ListRehearsalsAsync(groupId, ct)))
            .RequireAuthorization(Permissions.ServersRead);
        f.MapPost("/validate", async (ValidateFailoverRequest req, FailoverService svc, CancellationToken ct) => Results.Ok(await svc.ValidateAsync(req, ct)))
            .RequireAuthorization(Permissions.FailoverRequest);
        f.MapPost("/", async (CreateFailoverRequest req, FailoverService svc, HttpContext http, CancellationToken ct) =>
        {
            var op = await svc.RequestFailoverAsync(req, http.ToActor(), ct);
            return Results.Created($"/api/v1/failovers/{op.Id}", op);
        }).RequireAuthorization(Permissions.FailoverRequest);
        f.MapGet("/", async (Guid? groupId, int? take, FailoverService svc, CancellationToken ct) => Results.Ok(await svc.ListAsync(groupId, take ?? 50, ct)))
            .RequireAuthorization(Permissions.ServersRead);
        f.MapGet("/{id:guid}", async (Guid id, FailoverService svc, CancellationToken ct)
            => await svc.GetAsync(id, ct) is { } op ? Results.Ok(op) : Results.NotFound())
            .RequireAuthorization(Permissions.ServersRead);
        f.MapGet("/{id:guid}/steps", async (Guid id, FailoverService svc, CancellationToken ct)
            => await svc.GetAsync(id, ct) is { } op ? Results.Ok(op.Steps) : Results.NotFound())
            .RequireAuthorization(Permissions.ServersRead);
        f.MapPost("/{id:guid}/approve", async (Guid id, ApproveFailoverRequest? req, FailoverService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.ApproveAsync(id, http.ToActor(), ct, req?.MfaCode)))
            .RequireAuthorization(Permissions.FailoverApprove);
        f.MapPost("/{id:guid}/execute", async (Guid id, FailoverService svc, HttpContext http, CancellationToken ct)
            => Results.Accepted($"/api/v1/failovers/{id}", await svc.ExecuteAsync(id, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.FailoverRequest);
        f.MapPost("/{id:guid}/resume", async (Guid id, FailoverService svc, HttpContext http, CancellationToken ct)
            => Results.Accepted($"/api/v1/failovers/{id}", await svc.ResumeAsync(id, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.FailoverRequest);
        f.MapPost("/{id:guid}/cancel", async (Guid id, FailoverService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.CancelAsync(id, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.FailoverRequest);

        v1.MapPost("/failbacks", async (CreateFailbackRequest req, FailoverService svc, HttpContext http, CancellationToken ct) =>
        {
            var op = await svc.RequestRebuildAsync(req, http.ToActor(), ct);
            return Results.Created($"/api/v1/failovers/{op.Id}", op);
        }).WithTags("Failover").RequireAuthorization(Permissions.FailoverRequest);
    }
}

/// <summary>
/// Avança as operações em execução a cada 2 s (SDD §16.4). Estado só no banco: reiniciar a API retoma de onde parou (CT024).
/// </summary>
internal sealed class FailoverOrchestrator(IServiceScopeFactory scopes, ILogger<FailoverOrchestrator> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var ids = await scope.ServiceProvider.GetRequiredService<FailoverService>().ListRunningAsync(stoppingToken);
                foreach (var id in ids)
                {
                    using var opScope = scopes.CreateScope();
                    await opScope.ServiceProvider.GetRequiredService<FailoverService>().AdvanceAsync(id, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Falha ao avançar operações de failover."); }
        }
    }
}

/// <summary>
/// Monitor do failover automático (SDD §22.3): a cada 5 s reavalia os grupos em modo automático.
/// Quem executa a operação disparada continua sendo o <see cref="FailoverOrchestrator"/>.
/// </summary>
internal sealed class AutomaticFailoverMonitor(IServiceScopeFactory scopes, ILogger<AutomaticFailoverMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(FailoverService.AutomaticInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var ids = await scope.ServiceProvider.GetRequiredService<FailoverService>().ListAutomaticGroupsAsync(stoppingToken);
                foreach (var id in ids)
                {
                    try
                    {
                        using var groupScope = scopes.CreateScope();
                        await groupScope.ServiceProvider.GetRequiredService<FailoverService>().EvaluateAutomaticAsync(id, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Falha ao avaliar o failover automático do grupo {Group}.", id); }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Falha no monitor de failover automático."); }
        }
    }
}
