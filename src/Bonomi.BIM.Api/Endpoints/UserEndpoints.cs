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

internal static partial class UserEndpoints
{
    private static readonly string[] BlockedIdentityRoutes =
        ["/register", "/forgotPassword", "/resetPassword", "/confirmEmail", "/resendConfirmationEmail"];
    private const string AuthPrefix = "/api/v1/auth";

    public static void MapAuthEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGroup("/auth").WithTags("Auth").RequireRateLimiting(Bonomi.BIM.Api.Security.Hardening.AuthPolicy).MapIdentityApi<BimUser>();
    }

    /// <summary>Autocadastro e recuperação por e-mail ficam desabilitados (SDD §12.1). Roda antes do model binding.</summary>
    public static IApplicationBuilder UseBlockedIdentityRoutes(this IApplicationBuilder app)
        => app.Use(async (ctx, next) =>
        {
            // Troca de senha pelo Identity não audita nem encerra sessões: usa-se /users/me/password (SDD §40, D84).
            var path = (ctx.Request.Path.Value ?? "").TrimEnd('/');
            if (path.StartsWith(AuthPrefix + "/", StringComparison.OrdinalIgnoreCase)
                && (BlockedIdentityRoutes.Any(r => path.EndsWith(r, StringComparison.OrdinalIgnoreCase))
                    || HttpMethods.IsPost(ctx.Request.Method) && path.EndsWith("/manage/info", StringComparison.OrdinalIgnoreCase)))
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
                user.TwoFactorEnabled, enforce && MfaRule.IsRequired(roles), MfaRule.IsSatisfied(roles, amr, enforce), user.DisplayName));
        }).RequireAuthorization();

        g.MapGet("/", async (UserManager<BimUser> users) =>
        {
            var list = new List<UserDto>();
            foreach (var u in await users.Users.OrderBy(u => u.Email).ToListAsync())
                list.Add(await ToDtoAsync(users, u));
            return Results.Ok(list);
        }).RequireAuthorization(Permissions.UsersManage);

        g.MapPost("/", async (CreateUserRequest req, UserManager<BimUser> users, IAuditLog audit, IClock clock, BimDbContext db, HttpContext http) =>
        {
            var invalid = req.Roles.Where(r => !RolePermissions.IsKnownRole(r)).ToList();
            if (req.Roles.Count == 0 || invalid.Count > 0)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["roles"] = [$"Perfis inválidos: {string.Join(", ", invalid)}"] });

            var user = new BimUser { Id = Guid.CreateVersion7(), UserName = req.Email, Email = req.Email, EmailConfirmed = true, CreatedAt = clock.UtcNow, DisplayName = Name(req.DisplayName) };
            var created = await users.CreateAsync(user, req.Password);
            if (!created.Succeeded)
                return Results.ValidationProblem(created.Errors.GroupBy(e => e.Code).ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray()),
                    detail: string.Join(" ", created.Errors.Select(e => e.Description).Distinct()));
            await users.AddToRolesAsync(user, req.Roles);

            var actor = http.ToActor();
            await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "user.create", $"user/{user.Id}", "Success",
                $"email={req.Email} roles={string.Join(',', req.Roles)}", clock.UtcNow), http.RequestAborted);
            await db.SaveChangesAsync(http.RequestAborted);

            return Results.Created($"/api/v1/users/{user.Id}", new UserDto(user.Id, user.Email, req.Roles, false, user.DisplayName));
        }).RequireAuthorization(Permissions.UsersManage);

        MapAccountEndpoints(g);
    }

    public static void MapAuditEndpoints(this RouteGroupBuilder v1)
    {
        // Filtros (US006, SDD §17.5): ator, ação (prefixo), alvo (contém), período, paginação por sequência (before).
        v1.MapGet("/audit", async ([AsParameters] AuditFilter f, BimDbContext db, Bonomi.BIM.Application.Audit.AuditCheckpointService checkpoints, CancellationToken ct) =>
        {
            var all = await db.AuditLogs.AsNoTracking().OrderBy(a => a.Sequence).ToListAsync(ct);
            var take = Math.Clamp(f.Take ?? 100, 1, 1000);
            var page = Filter(all, f).OrderByDescending(a => a.Sequence).Take(take + 1).ToList();
            var items = page.Take(take).Select(ToDto).ToList();
            // SDD §26 (D37): verifica a partir do último checkpoint assinado; sem checkpoint, a cadeia toda.
            return Results.Ok(new AuditPage(items, await checkpoints.QuickVerifyAsync(ct), page.Count > take ? items[^1].Sequence : null));
        }).WithTags("Audit").RequireAuthorization(Permissions.AuditRead);

        v1.MapGet("/audit/verify", async (Bonomi.BIM.Application.Audit.AuditCheckpointService svc, CancellationToken ct) => Results.Ok(await svc.VerifyAsync(ct)))
            .WithTags("Audit").RequireAuthorization(Permissions.AuditRead);
        v1.MapGet("/audit/checkpoints", async (Bonomi.BIM.Application.Audit.AuditCheckpointService svc, CancellationToken ct) => Results.Ok(await svc.ExportAsync(ct)))
            .WithTags("Audit").RequireAuthorization(Permissions.AuditRead);
        // Cria agora (o trabalho de fundo cria de hora em hora). Só assina o topo da cadeia: não muda registro nenhum.
        v1.MapPost("/audit/checkpoints", async (Bonomi.BIM.Application.Audit.AuditCheckpointService svc, CancellationToken ct) =>
        {
            await svc.CreateIfDueAsync(ct);
            var last = (await svc.ExportAsync(ct)).Items.LastOrDefault();
            return last is null ? Results.Conflict(new { detail = "A auditoria ainda está vazia." }) : Results.Ok(last);
        }).WithTags("Audit").RequireAuthorization(Permissions.AuditRead);

        v1.MapGet("/audit/export", async ([AsParameters] AuditFilter f, BimDbContext db, CancellationToken ct) =>
        {
            var all = await db.AuditLogs.AsNoTracking().OrderBy(a => a.Sequence).ToListAsync(ct);
            var sb = new System.Text.StringBuilder("sequence,at,actor,origin,action,target,result,details,hash\n");
            foreach (var a in Filter(all, f).OrderByDescending(a => a.Sequence).Take(Math.Clamp(f.Take ?? 10_000, 1, 50_000)))
                sb.AppendJoin(',', a.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture), a.At.ToString("O"), Csv(a.Actor), Csv(a.Origin),
                    Csv(a.Action), Csv(a.Target), Csv(a.Result), Csv(a.Details), a.Hash).Append('\n');
            return Results.File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(sb.ToString())).ToArray(),
                "text/csv; charset=utf-8", $"auditoria-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");
        }).WithTags("Audit").RequireAuthorization(Permissions.AuditRead);
    }

    internal sealed record AuditFilter(string? Actor, string? Action, string? Target, DateTimeOffset? From, DateTimeOffset? To, long? Before, int? Take);

    private static IEnumerable<AuditEntry> Filter(IEnumerable<AuditEntry> all, AuditFilter f) => all.Where(a =>
        (string.IsNullOrWhiteSpace(f.Actor) || a.Actor.Contains(f.Actor.Trim(), StringComparison.OrdinalIgnoreCase))
        && (string.IsNullOrWhiteSpace(f.Action) || a.Action.StartsWith(f.Action.Trim(), StringComparison.OrdinalIgnoreCase))
        && (string.IsNullOrWhiteSpace(f.Target) || a.Target.Contains(f.Target.Trim(), StringComparison.OrdinalIgnoreCase))
        && (f.From is null || a.At >= f.From) && (f.To is null || a.At < f.To)
        && (f.Before is null || a.Sequence < f.Before));

    private static AuditEntryDto ToDto(AuditEntry a) => new(a.Sequence, a.At, a.Actor, a.Origin, a.Action, a.Target, a.Result, a.Details);

    /// <summary>CSV seguro para planilhas: aspas e neutraliza fórmulas (=, +, -, @).</summary>
    internal static string Csv(string? v)
    {
        if (string.IsNullOrEmpty(v)) return "";
        if (v[0] is '=' or '+' or '-' or '@' or '\t' or '\r') v = "'" + v;
        return "\"" + v.Replace("\"", "\"\"") + "\"";
    }
}
