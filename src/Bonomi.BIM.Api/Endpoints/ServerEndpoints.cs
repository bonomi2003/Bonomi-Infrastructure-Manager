using Bonomi.BIM.Api.Security;
using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Servers;

namespace Bonomi.BIM.Api.Endpoints;

internal static class ServerEndpoints
{
    public static void MapServerEndpoints(this RouteGroupBuilder v1)
    {
        var g = v1.MapGroup("/servers").WithTags("Servers");

        g.MapGet("/", async (ServerService svc, Guid? environmentId, int? page, int? pageSize, CancellationToken ct)
            => Results.Ok(await svc.ListAsync(environmentId, page ?? 1, pageSize ?? 50, ct)))
            .RequireAuthorization(Permissions.ServersRead);

        g.MapPost("/", async (CreateServerRequest req, ServerService svc, HttpContext http, IConfiguration cfg, CancellationToken ct) =>
        {
            var result = await svc.RegisterAsync(req, http.ToActor(), ct) with { AgentGatewayUrl = cfg["AgentGateway:PublicUrl"] };
            return Results.Created($"/api/v1/servers/{result.Server.Id}", result);
        }).RequireAuthorization(Permissions.ServersWrite);

        g.MapGet("/{id:guid}", async (Guid id, ServerService svc, CancellationToken ct)
            => await svc.GetAsync(id, ct) is { } s ? Results.Ok(s) : Results.NotFound())
            .RequireAuthorization(Permissions.ServersRead);

        g.MapGet("/{id:guid}/metrics", async (Guid id, int? take, ServerService svc, CancellationToken ct)
            => Results.Ok(await svc.GetMetricsAsync(id, take ?? 120, ct)))
            .RequireAuthorization(Permissions.ServersRead);

        g.MapPut("/{id:guid}", async (Guid id, CreateServerRequest req, ServerService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.UpdateAsync(id, req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.ServersWrite);

        // Remoção lógica: revoga o agente e esconde o servidor; bloqueada se em uso por sincronização/failover (409).
        g.MapDelete("/{id:guid}", async (Guid id, string? reason, ServerService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.RemoveAsync(id, reason ?? "", http.ToActor(), ct);
            return Results.NoContent();
        }).RequireAuthorization(Permissions.ServersWrite);

        g.MapPost("/{id:guid}/maintenance", async (Guid id, MaintenanceRequest req, ServerService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.SetMaintenanceAsync(id, req.Enabled, http.ToActor(), ct);
            return Results.NoContent();
        }).RequireAuthorization(Permissions.ServersWrite);
    }

    public static void MapAgentEndpoints(this RouteGroupBuilder v1)
    {
        var g = v1.MapGroup("/agents").WithTags("Agents");

        g.MapPost("/enroll", async (EnrollAgentRequest req, ServerService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.EnrollAgentAsync(req, http.Connection.RemoteIpAddress?.ToString() ?? "unknown", ct)));

        g.MapPost("/{id:guid}/heartbeat", async (Guid id, HeartbeatRequest req, ServerService svc, HttpContext http, CancellationToken ct) =>
        {
            var auth = http.Request.Headers.Authorization.ToString();
            var credential = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth["Bearer ".Length..].Trim() : "";
            return Results.Ok(await svc.RecordHeartbeatAsync(id, credential, req, ct));
        });

        g.MapPost("/{id:guid}/revoke", async (Guid id, RevokeAgentRequest req, ServerService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.RevokeAgentAsync(id, req.Reason, http.ToActor(), ct);
            return Results.NoContent();
        }).RequireAuthorization(Permissions.AgentsRevoke);
    }

    public static void MapDashboardEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGet("/dashboard/summary", async (Guid? environmentId, ServerService svc, Bonomi.BIM.Application.Docker.DockerService docker, CancellationToken ct) =>
            {
                var summary = await svc.GetDashboardSummaryAsync(environmentId, ct);
                var (running, stopped) = await docker.CountContainersAsync(ct);
                return Results.Ok(summary with { ContainersRunning = running, ContainersStopped = stopped });
            })
            .WithTags("Dashboard")
            .RequireAuthorization(Permissions.ServersRead);
    }
}
