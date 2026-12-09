using System.Security.Claims;
using Bonomi.BIM.Api.Security;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Contracts.Users;
using Bonomi.BIM.Domain.Audit;
using Bonomi.BIM.Infrastructure.Identity;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Bonomi.BIM.Api.Endpoints;

internal static class UserEndpoints
{
    private static readonly string[] BlockedIdentityRoutes =
        ["/register", "/forgotPassword", "/resetPassword", "/confirmEmail", "/resendConfirmationEmail"];

    public static void MapAuthEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGroup("/auth").WithTags("Auth").MapIdentityApi<BimUser>();
    }

    /// <summary>Autocadastro e recuperação por e-mail ficam desabilitados (SDD §12.1). Roda antes do model binding.</summary>
    public static IApplicationBuilder UseBlockedIdentityRoutes(this IApplicationBuilder app)
        => app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";
            if (path.StartsWith("/api/v1/auth/", StringComparison.OrdinalIgnoreCase)
                && BlockedIdentityRoutes.Any(r => path.EndsWith(r, StringComparison.OrdinalIgnoreCase)))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next();
        });

    public static void MapUserEndpoints(this RouteGroupBuilder v1)
    {
        var g = v1.MapGroup("/users").WithTags("Users");

        g.MapGet("/me", async (ClaimsPrincipal principal, UserManager<BimUser> users, IConfiguration config) =>
        {
            var user = await users.GetUserAsync(principal);
            if (user is null) return Results.Unauthorized();
            var roles = (await users.GetRolesAsync(user)).ToList();
            var amr = principal.FindAll("amr").Select(c => c.Value).ToList();
            var enforce = config.GetValue("Security:RequireMfaForAdmins", true);
            return Results.Ok(new CurrentUserDto(user.Id, user.Email!, roles, RolePermissions.For(roles).Order().ToList(),
                user.TwoFactorEnabled, enforce && MfaRule.IsRequired(roles), MfaRule.IsSatisfied(roles, amr, enforce)));
        }).RequireAuthorization();

        g.MapGet("/", async (UserManager<BimUser> users) =>
        {
            var list = new List<UserDto>();
            foreach (var u in await users.Users.OrderBy(u => u.Email).ToListAsync())
                list.Add(new UserDto(u.Id, u.Email!, (await users.GetRolesAsync(u)).ToList(), u.TwoFactorEnabled));
            return Results.Ok(list);
        }).RequireAuthorization(Permissions.UsersManage);

        g.MapPost("/", async (CreateUserRequest req, UserManager<BimUser> users, IAuditLog audit, IClock clock, BimDbContext db, HttpContext http) =>
        {
            var invalid = req.Roles.Where(r => !RolePermissions.IsKnownRole(r)).ToList();
            if (req.Roles.Count == 0 || invalid.Count > 0)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["roles"] = [$"Perfis inválidos: {string.Join(", ", invalid)}"] });

            var user = new BimUser { Id = Guid.CreateVersion7(), UserName = req.Email, Email = req.Email, EmailConfirmed = true, CreatedAt = clock.UtcNow };
            var created = await users.CreateAsync(user, req.Password);
            if (!created.Succeeded)
                return Results.ValidationProblem(created.Errors.GroupBy(e => e.Code).ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray()));
            await users.AddToRolesAsync(user, req.Roles);

            var actor = http.ToActor();
            await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "user.create", $"user/{user.Id}", "Success",
                $"email={req.Email} roles={string.Join(',', req.Roles)}", clock.UtcNow), http.RequestAborted);
            await db.SaveChangesAsync(http.RequestAborted);

            return Results.Created($"/api/v1/users/{user.Id}", new UserDto(user.Id, user.Email, req.Roles, false));
        }).RequireAuthorization(Permissions.UsersManage);
    }

    public static void MapAuditEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGet("/audit", async (int? take, BimDbContext db, CancellationToken ct) =>
        {
            // Verificação completa da cadeia: aceitável no MVP; evoluir para checkpoints assinados.
            var all = await db.AuditLogs.AsNoTracking().OrderBy(a => a.Sequence).ToListAsync(ct);
            var items = all.OrderByDescending(a => a.Sequence).Take(Math.Clamp(take ?? 100, 1, 1000))
                .Select(a => new AuditEntryDto(a.Sequence, a.At, a.Actor, a.Origin, a.Action, a.Target, a.Result, a.Details)).ToList();
            return Results.Ok(new AuditPage(items, AuditEntry.VerifyChain(all)));
        }).WithTags("Audit").RequireAuthorization(Permissions.AuditRead);
    }
}
