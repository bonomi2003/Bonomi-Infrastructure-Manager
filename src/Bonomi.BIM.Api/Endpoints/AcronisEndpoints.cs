using Bonomi.BIM.Api.Security;
using Bonomi.BIM.Application.Acronis;
using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Contracts.Acronis;

namespace Bonomi.BIM.Api.Endpoints;

/// <summary>Monitoramento do Acronis Cyber Protect Cloud (SDD §28.4).</summary>
internal static class AcronisEndpoints
{
    public static void MapAcronisEndpoints(this RouteGroupBuilder v1)
    {
        var g = v1.MapGroup("/integrations/acronis").WithTags("Acronis");
        g.MapGet("/", async (AcronisService svc, CancellationToken ct) => Results.Ok(await svc.GetAsync(ct)))
            .RequireAuthorization(Permissions.ServersRead);
        g.MapPut("/", async (SaveAcronisIntegrationRequest req, AcronisService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.SaveAsync(req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.AlertsManage);
        g.MapPost("/test", async (AcronisService svc, HttpContext http, CancellationToken ct) => Results.Ok(await svc.TestAsync(http.ToActor(), ct)))
            .RequireAuthorization(Permissions.AlertsManage);
        g.MapPost("/sync", async (AcronisService svc, CancellationToken ct) => Results.Ok(await svc.SyncAsync(ct)))
            .RequireAuthorization(Permissions.AlertsManage);
        g.MapGet("/workloads", async (AcronisService svc, CancellationToken ct) => Results.Ok(await svc.ListWorkloadsAsync(ct)))
            .RequireAuthorization(Permissions.ServersRead);

        // Várias contas (SDD §32, D63).
        var accounts = g.MapGroup("/accounts");
        accounts.MapGet("/", async (AcronisService svc, CancellationToken ct) => Results.Ok(await svc.ListAccountsAsync(ct)))
            .RequireAuthorization(Permissions.ServersRead);
        accounts.MapPost("/", async (SaveAcronisAccountRequest req, AcronisService svc, HttpContext http, CancellationToken ct) =>
        {
            var created = await svc.CreateAccountAsync(req, http.ToActor(), ct);
            return Results.Created($"/api/v1/integrations/acronis/accounts/{created.Id}", created);
        }).RequireAuthorization(Permissions.AlertsManage);
        accounts.MapPut("/{id:guid}", async (Guid id, SaveAcronisAccountRequest req, AcronisService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.UpdateAccountAsync(id, req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.AlertsManage);
        accounts.MapDelete("/{id:guid}", async (Guid id, AcronisService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.DeleteAccountAsync(id, http.ToActor(), ct);
            return Results.NoContent();
        }).RequireAuthorization(Permissions.AlertsManage);
        accounts.MapPost("/{id:guid}/test", async (Guid id, AcronisService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.TestAccountAsync(id, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.AlertsManage);
        accounts.MapPost("/{id:guid}/sync", async (Guid id, AcronisService svc, CancellationToken ct) => Results.Ok(await svc.SyncAccountAsync(id, ct)))
            .RequireAuthorization(Permissions.AlertsManage);
    }
}
