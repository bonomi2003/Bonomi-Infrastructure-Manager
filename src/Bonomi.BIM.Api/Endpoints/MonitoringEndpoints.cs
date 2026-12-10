using Bonomi.BIM.Api.Security;
using Bonomi.BIM.Application.Monitoring;
using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Contracts.Monitoring;

namespace Bonomi.BIM.Api.Endpoints;

/// <summary>Aplicações, alertas, incidentes e canais de notificação (seções 16 e 17 da especificação, SDD §17.6).</summary>
internal static class MonitoringEndpoints
{
    public static void MapMonitoringEndpoints(this RouteGroupBuilder v1)
    {
        var apps = v1.MapGroup("/applications").WithTags("Applications");
        apps.MapGet("/", async (ApplicationService svc, CancellationToken ct) => Results.Ok(await svc.ListAsync(ct)))
            .RequireAuthorization(Permissions.ServersRead);
        apps.MapGet("/settings", (ApplicationService svc) => Results.Ok(svc.Settings)).RequireAuthorization(Permissions.ServersRead);
        apps.MapPost("/", async (SaveApplicationRequest req, ApplicationService svc, HttpContext http, CancellationToken ct) =>
        {
            var app = await svc.CreateAsync(req, http.ToActor(), ct);
            return Results.Created($"/api/v1/applications/{app.Id}", app);
        }).RequireAuthorization(Permissions.AppsManage);
        apps.MapGet("/{id:guid}", async (Guid id, ApplicationService svc, CancellationToken ct)
            => await svc.GetAsync(id, ct) is { } a ? Results.Ok(a) : Results.NotFound())
            .RequireAuthorization(Permissions.ServersRead);
        apps.MapPut("/{id:guid}", async (Guid id, SaveApplicationRequest req, ApplicationService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.UpdateAsync(id, req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.AppsManage);
        apps.MapDelete("/{id:guid}", async (Guid id, ApplicationService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.DeleteAsync(id, http.ToActor(), ct);
            return Results.NoContent();
        }).RequireAuthorization(Permissions.AppsManage);
        apps.MapGet("/{id:guid}/checks", async (Guid id, Guid? endpointId, int? take, ApplicationService svc, CancellationToken ct)
            => Results.Ok(await svc.ListChecksAsync(id, endpointId, Math.Clamp(take ?? 100, 1, 2000), ct)))
            .RequireAuthorization(Permissions.ServersRead);
        apps.MapGet("/{id:guid}/outages", async (Guid id, ApplicationService svc, CancellationToken ct) => Results.Ok(await svc.ListOutagesAsync(id, ct)))
            .RequireAuthorization(Permissions.ServersRead);
        apps.MapGet("/{id:guid}/availability", async (Guid id, int? days, ApplicationService svc, CancellationToken ct)
            => Results.Ok(await svc.AvailabilityAsync(id, Math.Clamp(days ?? 7, 1, 7), ct)))
            .RequireAuthorization(Permissions.ServersRead);
        apps.MapPost("/{id:guid}/maintenance", async (Guid id, ScheduleMaintenanceRequest req, ApplicationService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.ScheduleMaintenanceAsync(id, req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.AppsManage);
        apps.MapDelete("/{id:guid}/maintenance/{windowId:guid}", async (Guid id, Guid windowId, ApplicationService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.EndMaintenanceAsync(id, windowId, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.AppsManage);

        var rules = v1.MapGroup("/alert-rules").WithTags("Alerts");
        rules.MapGet("/", async (AlertService svc, CancellationToken ct) => Results.Ok(await svc.ListRulesAsync(ct)))
            .RequireAuthorization(Permissions.ServersRead);
        rules.MapPut("/{key}", async (string key, UpdateAlertRuleRequest req, AlertService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.UpdateRuleAsync(key, req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.AlertsManage);
        v1.MapGet("/alerts", async (AlertService svc, CancellationToken ct) => Results.Ok(await svc.ListActiveAsync(ct)))
            .WithTags("Alerts").RequireAuthorization(Permissions.ServersRead);

        var channels = v1.MapGroup("/notification-channels").WithTags("Alerts").RequireAuthorization(Permissions.AlertsManage);
        channels.MapGet("/", async (AlertService svc, CancellationToken ct) => Results.Ok(await svc.ListChannelsAsync(ct)));
        channels.MapPut("/{kind}", async (string kind, SaveNotificationChannelRequest req, AlertService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.SaveChannelAsync(kind, req, http.ToActor(), ct)));
        channels.MapPost("/{kind}/test", async (string kind, AlertService svc, HttpContext http, CancellationToken ct) =>
        {
            var error = await svc.TestChannelAsync(kind, http.ToActor(), ct);
            return Results.Ok(new ChannelTestResult(error is null, error));
        });
        v1.MapGet("/notification-deliveries", async (int? take, AlertService svc, CancellationToken ct)
            => Results.Ok(await svc.ListDeliveriesAsync(Math.Clamp(take ?? 100, 1, 500), ct)))
            .WithTags("Alerts").RequireAuthorization(Permissions.AlertsManage);

        var inc = v1.MapGroup("/incidents").WithTags("Incidents");
        inc.MapGet("/", async (string? status, int? take, AlertService svc, CancellationToken ct) =>
        {
            bool? open = status?.ToLowerInvariant() switch { "open" => true, "resolved" => false, _ => null };
            return Results.Ok(await svc.ListIncidentsAsync(open, Math.Clamp(take ?? 100, 1, 500), ct));
        }).RequireAuthorization(Permissions.ServersRead);
        inc.MapGet("/metrics", async (int? days, AlertService svc, CancellationToken ct)
            => Results.Ok(await svc.MetricsAsync(Math.Clamp(days ?? 30, 1, 365), ct)))
            .RequireAuthorization(Permissions.ServersRead);
        inc.MapGet("/{id:guid}", async (Guid id, AlertService svc, CancellationToken ct)
            => await svc.GetIncidentAsync(id, ct) is { } i ? Results.Ok(i) : Results.NotFound())
            .RequireAuthorization(Permissions.ServersRead);
        inc.MapGet("/{id:guid}/report", async (Guid id, AlertService svc, CancellationToken ct)
            => Results.Text(await svc.ReportAsync(id, ct), "text/markdown; charset=utf-8"))
            .RequireAuthorization(Permissions.ServersRead);
        inc.MapPost("/{id:guid}/acknowledge", async (Guid id, AlertService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.AcknowledgeAsync(id, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.IncidentsManage);
        inc.MapPost("/{id:guid}/assign", async (Guid id, AssignIncidentRequest req, AlertService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.AssignAsync(id, req.Assignee, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.IncidentsManage);
        inc.MapPost("/{id:guid}/notes", async (Guid id, IncidentNoteRequest req, AlertService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.AddNoteAsync(id, req.Text, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.IncidentsManage);
        inc.MapPost("/{id:guid}/resolve", async (Guid id, ResolveIncidentRequest req, AlertService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.ResolveAsync(id, req.RootCause, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.IncidentsManage);
    }
}

/// <summary>
/// Laços do monitoramento (SDD §17.1–17.4): health checks a cada 5 s (cada endpoint no seu intervalo), avaliação de alertas
/// a cada 15 s (ou logo após uma falha), envio da caixa de saída a cada 5 s, agenda do teste de restauração a cada minuto
/// (SDD §19.3) e, de hora em hora, retenção (SDD §18.2).
/// Monitoring:WorkersEnabled=false desliga (testes de API que controlam o tempo).
/// </summary>
internal sealed class MonitoringWorker(IServiceScopeFactory scopes, IHealthProbe probe, ILogger<MonitoringWorker> logger, IConfiguration config) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private readonly Dictionary<Guid, DateTimeOffset> _lastRun = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Safe("regras", async sp => await sp.GetRequiredService<AlertService>().EnsureRulesAsync(stoppingToken));
        var tick = 0L;
        var lastRetention = DateTimeOffset.MinValue;
        var lastCheckpoint = DateTimeOffset.MinValue;
        var checkpointEvery = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Audit:CheckpointIntervalMinutes", 60), 1, 1440));
        using var timer = new PeriodicTimer(Tick);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            tick++;
            HealthCheckRound? round = null;
            await Safe("health checks", async sp => round = await sp.GetRequiredService<ApplicationService>().RunDueChecksAsync(probe, _lastRun, stoppingToken));
            // Avaliação imediata quando algo falhou ou mudou: detecção em até 45 s (seção 23, SDD §18.3).
            if (tick % 3 == 0 || round?.NeedsEvaluation == true)
                await Safe("avaliação de alertas", async sp => await sp.GetRequiredService<AlertService>().EvaluateAsync(stoppingToken));
            await Safe("notificações", async sp => await sp.GetRequiredService<AlertService>().DispatchAsync(stoppingToken));
            // Teste de restauração semanal (SDD §19.3): confere a agenda uma vez por minuto.
            if (tick % 12 == 0)
                await Safe("teste de restauração agendado", async sp =>
                {
                    var n = await sp.GetRequiredService<Bonomi.BIM.Application.Databases.DatabaseService>().RequestDueRestoreTestsAsync(stoppingToken);
                    if (n > 0) logger.LogInformation("Teste de restauração semanal pedido para {Count} banco(s).", n);
                });
            if (DateTimeOffset.UtcNow - lastCheckpoint > checkpointEvery)
            {
                lastCheckpoint = DateTimeOffset.UtcNow;
                // Checkpoint assinado da auditoria (SDD §26, D36): só se a cadeia cresceu.
                await Safe("checkpoint da auditoria", async sp =>
                {
                    var c = await sp.GetRequiredService<Bonomi.BIM.Application.Audit.AuditCheckpointService>().CreateIfDueAsync(stoppingToken);
                    if (c is not null) logger.LogInformation("Checkpoint da auditoria assinado na sequência {Sequence}.", c.Sequence);
                });
            }
            // Acronis (SDD §28, D44): confere a cada minuto se a sincronização venceu.
            if (tick % 12 == 6)
                await Safe("Acronis", async sp =>
                {
                    var svc = sp.GetRequiredService<Bonomi.BIM.Application.Acronis.AcronisService>();
                    var r = await svc.SyncIfDueAsync(TimeSpan.FromMinutes((await svc.GetAsync(stoppingToken)).SyncMinutes), stoppingToken);
                    if (r is { Ok: false }) logger.LogWarning("Acronis: sincronização falhou: {Error}", r.Error);
                });
            if (DateTimeOffset.UtcNow - lastRetention > TimeSpan.FromHours(1))
            {
                lastRetention = DateTimeOffset.UtcNow;
                await Safe("limpeza", async sp => await sp.GetRequiredService<ApplicationService>().PurgeAsync(stoppingToken));
                await Safe("retenção", async sp =>
                {
                    var r = await sp.GetRequiredService<Bonomi.BIM.Application.Retention.RetentionService>().RunAsync(stoppingToken);
                    logger.LogInformation("Retenção: {Hours} hora(s) consolidada(s); apagados {Detailed} detalhes, {Consolidated} consolidados, {Ops} operações.",
                        r.HoursConsolidated, r.DetailedMetricsDeleted, r.ConsolidatedMetricsDeleted, r.OperationsDeleted);
                });
            }
        }
    }

    private async Task Safe(string what, Func<IServiceProvider, Task> work)
    {
        try
        {
            using var scope = scopes.CreateScope();
            await work(scope.ServiceProvider);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Falha no monitoramento ({What}).", what);
        }
    }
}
