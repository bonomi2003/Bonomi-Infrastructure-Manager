using Bonomi.BIM.Api.Security;
using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Application.Sync;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Api.Endpoints;

/// <summary>Grupos de sincronização (seção 7 da especificação, SDD §15.5).</summary>
internal static class SyncEndpoints
{
    public static void MapSyncEndpoints(this RouteGroupBuilder v1)
    {
        var g = v1.MapGroup("/sync-groups").WithTags("Sync");

        g.MapGet("/", async (SyncService svc, CancellationToken ct) => Results.Ok(await svc.ListGroupsAsync(ct)))
            .RequireAuthorization(Permissions.ServersRead);

        g.MapGet("/{id:guid}", async (Guid id, SyncService svc, CancellationToken ct)
            => await svc.GetGroupAsync(id, ct) is { } group ? Results.Ok(group) : Results.NotFound())
            .RequireAuthorization(Permissions.ServersRead);

        g.MapGet("/{id:guid}/operations", async (Guid id, int? take, SyncService svc, CancellationToken ct)
            => Results.Ok(await svc.ListOperationsAsync(id, take ?? 100, ct)))
            .RequireAuthorization(Permissions.ServersRead);

        g.MapPost("/", async (CreateSyncGroupRequest req, SyncService svc, HttpContext http, CancellationToken ct) =>
        {
            var group = await svc.CreateGroupAsync(req, http.ToActor(), ct);
            return Results.Created($"/api/v1/sync-groups/{group.Id}", group);
        }).RequireAuthorization(Permissions.SyncManage);

        g.MapPost("/{id:guid}/pause", async (Guid id, SyncService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.PauseAsync(id, http.ToActor(), ct);
            return Results.Ok(await svc.GetGroupAsync(id, ct));
        }).RequireAuthorization(Permissions.SyncManage);

        g.MapPost("/{id:guid}/secondaries", async (Guid id, SyncSecondaryRequest req, SyncService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.AddSecondaryAsync(id, req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.SyncManage);

        g.MapPut("/{id:guid}/members/{memberId:guid}/shipping-path", async (Guid id, Guid memberId, ChangeShippingPathRequest req, SyncService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.ChangeShippingPathAsync(id, memberId, req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.SyncManage);

        g.MapDelete("/{id:guid}", async (Guid id, string? reason, SyncService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.RemoveGroupAsync(id, reason ?? "", http.ToActor(), ct);
            return Results.NoContent();
        }).RequireAuthorization(Permissions.SyncManage);

        // Escolha da pasta de entrega (SDD §21.5): o agente responde em /operations/{id}.
        v1.MapPost("/servers/{id:guid}/shipping-folders/browse", async (Guid id, SyncService svc, HttpContext http, CancellationToken ct)
            => Results.Accepted(null, await svc.RequestFolderBrowseAsync(id, http.ToActor(), ct)))
            .WithTags("Sync").RequireAuthorization(Permissions.SyncManage);

        v1.MapPost("/servers/{id:guid}/shipping-folders/test", async (Guid id, ShippingPathTestRequest req, SyncService svc, HttpContext http, CancellationToken ct)
            => Results.Accepted(null, await svc.RequestShippingPathTestAsync(id, req.Path, http.ToActor(), ct)))
            .WithTags("Sync").RequireAuthorization(Permissions.SyncManage);

        g.MapPost("/{id:guid}/resume", async (Guid id, SyncService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.ResumeAsync(id, http.ToActor(), ct);
            return Results.Ok(await svc.GetGroupAsync(id, ct));
        }).RequireAuthorization(Permissions.SyncManage);
    }
}
