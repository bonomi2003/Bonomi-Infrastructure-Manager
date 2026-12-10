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
    }
}
