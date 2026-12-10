using Bonomi.BIM.Api.Security;
using Bonomi.BIM.Application.Environments;
using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Contracts.Environments;

namespace Bonomi.BIM.Api.Endpoints;

/// <summary>Projetos e ambientes (SDD §19.1).</summary>
internal static class EnvironmentEndpoints
{
    public static void MapEnvironmentEndpoints(this RouteGroupBuilder v1)
    {
        var projects = v1.MapGroup("/projects").WithTags("Environments");
        projects.MapGet("/", async (EnvironmentService svc, CancellationToken ct) => Results.Ok(await svc.ListProjectsAsync(ct)))
            .RequireAuthorization(Permissions.ServersRead);
        projects.MapPost("/", async (SaveProjectRequest req, EnvironmentService svc, HttpContext http, CancellationToken ct) =>
        {
            var p = await svc.CreateProjectAsync(req, http.ToActor(), ct);
            return Results.Created($"/api/v1/projects/{p.Id}", p);
        }).RequireAuthorization(Permissions.EnvironmentsManage);

        var envs = v1.MapGroup("/environments").WithTags("Environments");
        envs.MapGet("/", async (EnvironmentService svc, CancellationToken ct) => Results.Ok(await svc.ListEnvironmentsAsync(ct)))
            .RequireAuthorization(Permissions.ServersRead);
        envs.MapPost("/", async (SaveEnvironmentRequest req, EnvironmentService svc, HttpContext http, CancellationToken ct) =>
        {
            var e = await svc.CreateEnvironmentAsync(req, http.ToActor(), ct);
            return Results.Created($"/api/v1/environments/{e.Id}", e);
        }).RequireAuthorization(Permissions.EnvironmentsManage);
        envs.MapPut("/{id:guid}", async (Guid id, SaveEnvironmentRequest req, EnvironmentService svc, HttpContext http, CancellationToken ct)
            => Results.Ok(await svc.UpdateEnvironmentAsync(id, req, http.ToActor(), ct)))
            .RequireAuthorization(Permissions.EnvironmentsManage);
        envs.MapDelete("/{id:guid}", async (Guid id, EnvironmentService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.DeleteEnvironmentAsync(id, http.ToActor(), ct);
            return Results.NoContent();
        }).RequireAuthorization(Permissions.EnvironmentsManage);
    }
}
