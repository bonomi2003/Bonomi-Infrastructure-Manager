using Bonomi.BIM.Contracts.Docker;
using Bonomi.BIM.Api.Security;
using Bonomi.BIM.Application.Docker;
using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Domain.Docker;

namespace Bonomi.BIM.Api.Endpoints;

/// <summary>Docker (seção 15 da especificação, SDD §13).</summary>
internal static class DockerEndpoints
{
    public static void MapDockerEndpoints(this RouteGroupBuilder v1)
    {
        var g = v1.MapGroup("/docker").WithTags("Docker");

        g.MapGet("/containers", async (Guid? serverId, DockerService svc, CancellationToken ct)
            => Results.Ok(await svc.ListContainersAsync(serverId, ct)))
            .RequireAuthorization(Permissions.ServersRead);

        g.MapGet("/containers/{id:guid}", async (Guid id, DockerService svc, CancellationToken ct)
            => await svc.GetContainerAsync(id, ct) is { } c ? Results.Ok(c) : Results.NotFound())
            .RequireAuthorization(Permissions.ServersRead);

        g.MapPost("/containers/{id:guid}/{action:regex(^(start|stop|restart|remove)$)}", async (Guid id, string action, DockerService svc, HttpContext http, CancellationToken ct) =>
        {
            var parsed = Enum.Parse<ContainerAction>(action, ignoreCase: true);
            var key = http.Request.Headers["Idempotency-Key"].ToString();
            var accepted = await svc.RequestActionAsync(id, parsed, key, http.ToActor(), ct);
            return Results.Accepted($"/api/v1/docker/operations/{accepted.OperationId}", accepted);
        }).RequireAuthorization(Permissions.DockerOperate);

        // Sprint 14 (SDD §24).
        g.MapPost("/containers/{id:guid}/logs", async (Guid id, ContainerLogsRequest req, DockerService svc, HttpContext http, CancellationToken ct) =>
        {
            var accepted = await svc.RequestLogsAsync(id, req, http.ToActor(), ct);
            return Results.Accepted($"/api/v1/operations/{accepted.OperationId}", accepted);
        }).RequireAuthorization(Permissions.DockerLogs);

        g.MapPut("/containers/{id:guid}/settings", async (Guid id, ContainerSettingsRequest req, DockerService svc, HttpContext http, CancellationToken ct) =>
        {
            var accepted = await svc.RequestSettingsAsync(id, req, http.ToActor(), ct);
            return Results.Accepted($"/api/v1/operations/{accepted.OperationId}", accepted);
        }).RequireAuthorization(Permissions.DockerOperate);

        g.MapPost("/servers/{serverId:guid}/resources", async (Guid serverId, DockerService svc, HttpContext http, CancellationToken ct) =>
        {
            var accepted = await svc.RequestResourcesAsync(serverId, http.ToActor(), ct);
            return Results.Accepted($"/api/v1/operations/{accepted.OperationId}", accepted);
        }).RequireAuthorization(Permissions.ServersRead);

        g.MapGet("/stacks", async (Guid? serverId, DockerService svc, CancellationToken ct)
            => Results.Ok(await svc.ListStacksAsync(serverId, ct)))
            .RequireAuthorization(Permissions.ServersRead);

        g.MapPost("/stacks/{serverId:guid}/{project}/{action:regex(^(start|stop|restart)$)}",
            async (Guid serverId, string project, string action, DockerService svc, HttpContext http, CancellationToken ct) =>
            Results.Accepted(null, await svc.RequestStackActionAsync(serverId, project, Enum.Parse<ContainerAction>(action, ignoreCase: true), http.ToActor(), ct)))
            .RequireAuthorization(Permissions.DockerOperate);

        g.MapGet("/operations", async (Guid? serverId, int? take, DockerService svc, CancellationToken ct)
            => Results.Ok(await svc.ListOperationsAsync(serverId, take ?? 50, ct)))
            .RequireAuthorization(Permissions.ServersRead);

        g.MapGet("/operations/{id:guid}", async (Guid id, DockerService svc, CancellationToken ct)
            => await svc.GetOperationAsync(id, ct) is { } o ? Results.Ok(o) : Results.NotFound())
            .RequireAuthorization(Permissions.ServersRead);

        // Operações de agente de qualquer módulo (Docker, backups): seção 15, "Operações assíncronas".
        v1.MapGet("/operations/{id:guid}", async (Guid id, DockerService svc, CancellationToken ct)
            => await svc.GetOperationAsync(id, ct) is { } o ? Results.Ok(o) : Results.NotFound())
            .WithTags("Operations").RequireAuthorization(Permissions.ServersRead);
    }
}
