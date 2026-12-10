using Bonomi.BIM.Api.Security;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Contracts.Databases;

namespace Bonomi.BIM.Api.Endpoints;

/// <summary>Bancos e backups (seção 15 da especificação, SDD §14.6).</summary>
internal static class DatabaseEndpoints
{
    public static void MapDatabaseEndpoints(this RouteGroupBuilder v1)
    {
        var g = v1.MapGroup("/databases").WithTags("Databases");

        g.MapGet("/", async (Guid? serverId, DatabaseService svc, CancellationToken ct)
            => Results.Ok(await svc.ListDatabasesAsync(serverId, ct)))
            .RequireAuthorization(Permissions.ServersRead);

        g.MapGet("/{id:guid}", async (Guid id, DatabaseService svc, CancellationToken ct)
            => await svc.GetDatabaseAsync(id, ct) is { } d ? Results.Ok(d) : Results.NotFound())
            .RequireAuthorization(Permissions.ServersRead);

        g.MapGet("/{id:guid}/backups", async (Guid id, int? take, DatabaseService svc, CancellationToken ct)
            => Results.Ok(await svc.ListBackupsAsync(id, take ?? 100, ct)))
            .RequireAuthorization(Permissions.ServersRead);

        g.MapPost("/{id:guid}/backups", async (Guid id, RequestBackupRequest req, DatabaseService svc, HttpContext http, CancellationToken ct) =>
        {
            var accepted = await svc.RequestBackupAsync(id, req.Type, http.Request.Headers["Idempotency-Key"].ToString(), http.ToActor(), ct);
            return Results.Accepted($"/api/v1/operations/{accepted.OperationId}", accepted);
        }).RequireAuthorization(Permissions.BackupsRun);

        // Política de backup por banco (SDD §19.2) e agenda do teste de restauração (§19.3).
        g.MapGet("/{id:guid}/backup-policy", async (Guid id, DatabaseService svc, CancellationToken ct)
            => Results.Ok(await svc.GetBackupPolicyAsync(id, ct)))
            .RequireAuthorization(Permissions.ServersRead);
        g.MapPut("/{id:guid}/backup-policy", async (Guid id, SaveBackupPolicyRequest req, DatabaseService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.SaveBackupPolicyAsync(id, req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.BackupsRun);

        // CT019: teste de restauração em banco isolado (SDD §18.4).
        g.MapGet("/{id:guid}/restore-tests", async (Guid id, int? take, DatabaseService svc, CancellationToken ct)
            => Results.Ok(await svc.ListRestoreTestsAsync(id, take ?? 20, ct)))
            .RequireAuthorization(Permissions.ServersRead);
        g.MapPost("/{id:guid}/restore-tests", async (Guid id, DatabaseService svc, HttpContext http, CancellationToken ct) =>
        {
            var accepted = await svc.RequestRestoreTestAsync(id, http.Request.Headers["Idempotency-Key"].ToString(), http.ToActor(), ct);
            return Results.Accepted($"/api/v1/operations/{accepted.OperationId}", accepted);
        }).RequireAuthorization(Permissions.BackupsRun);
    }
}
