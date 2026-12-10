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
