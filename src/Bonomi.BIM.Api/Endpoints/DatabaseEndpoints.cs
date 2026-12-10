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

        // Sprint 15 (SDD §25).
        g.MapPost("/servers/{serverId:guid}/diagnostics", async (Guid serverId, SqlDiagnosticsRequest req, DatabaseService svc, HttpContext http, CancellationToken ct) =>
        {
            var accepted = await svc.RequestDiagnosticsAsync(serverId, req, http.ToActor(), ct);
            return Results.Accepted($"/api/v1/operations/{accepted.OperationId}", accepted);
        }).RequireAuthorization(Permissions.DatabasesDiagnose);

        g.MapPost("/servers/{serverId:guid}", async (Guid serverId, CreateDatabaseRequest req, DatabaseService svc, HttpContext http, CancellationToken ct) =>
        {
            var accepted = await svc.RequestCreateDatabaseAsync(serverId, req, http.ToActor(), ct);
            return Results.Accepted($"/api/v1/operations/{accepted.OperationId}", accepted);
        }).RequireAuthorization(Permissions.DatabasesManage);

        g.MapPost("/{id:guid}/fix-options", async (Guid id, DatabaseService svc, HttpContext http, CancellationToken ct) =>
        {
            var accepted = await svc.RequestFixOptionsAsync(id, http.ToActor(), ct);
            return Results.Accepted($"/api/v1/operations/{accepted.OperationId}", accepted);
        }).RequireAuthorization(Permissions.DatabasesManage);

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

        // Restauração a ponto no tempo em banco novo (RF074, SDD §20).
        g.MapGet("/{id:guid}/recovery-window", async (Guid id, DatabaseService svc, CancellationToken ct)
            => Results.Ok(await svc.GetRecoveryWindowAsync(id, ct)))
            .RequireAuthorization(Permissions.ServersRead);
        g.MapGet("/{id:guid}/point-in-time", async (Guid id, DatabaseService svc, CancellationToken ct)
            => Results.Ok(await svc.ListPointInTimeRestoresAsync(id, ct)))
            .RequireAuthorization(Permissions.ServersRead);
        g.MapPost("/{id:guid}/point-in-time/preview", async (Guid id, PointInTimeRestoreRequest req, DatabaseService svc, CancellationToken ct)
            => Results.Ok(await svc.PreviewPointInTimeAsync(id, req, ct)))
            .RequireAuthorization(Permissions.RestoresRun);
        g.MapPost("/{id:guid}/point-in-time", async (Guid id, PointInTimeRestoreRequest req, DatabaseService svc, HttpContext http, CancellationToken ct) =>
        {
            var accepted = await svc.RequestPointInTimeAsync(id, req, http.Request.Headers["Idempotency-Key"].ToString(), http.ToActor(), ct);
            return Results.Accepted($"/api/v1/operations/{accepted.OperationId}", accepted);
        }).RequireAuthorization(Permissions.RestoresRun);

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
