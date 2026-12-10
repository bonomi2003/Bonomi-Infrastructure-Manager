using System.Security.Claims;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Mvc;

namespace Bonomi.BIM.Api.Security;

public sealed record PermissionRequirement(string Permission) : IAuthorizationRequirement;

/// <summary>Permissão derivada dos perfis + MFA obrigatória para perfis administrativos (SDD §12.2–12.3).</summary>
internal sealed class PermissionHandler(IConfiguration config) : AuthorizationHandler<PermissionRequirement>
{
    public const string MfaRequiredReason = "mfa_required";

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext ctx, PermissionRequirement req)
    {
        var roles = ctx.User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();
        if (!RolePermissions.For(roles).Contains(req.Permission)) return Task.CompletedTask;

        var enforce = config.GetValue("Security:RequireMfaForAdmins", true);
        var amr = ctx.User.FindAll("amr").Select(c => c.Value);
        if (!MfaRule.IsSatisfied(roles, amr, enforce))
        {
            ctx.Fail(new AuthorizationFailureReason(this, MfaRequiredReason));
            return Task.CompletedTask;
        }

        ctx.Succeed(req);
        return Task.CompletedTask;
    }
}

/// <summary>Devolve ProblemDetails em 403, sinalizando quando falta o segundo fator.</summary>
internal sealed class ProblemAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext ctx, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        if (result.Forbidden)
        {
            var mfa = result.AuthorizationFailure?.FailureReasons.Any(r => r.Message == PermissionHandler.MfaRequiredReason) == true;
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new ProblemDetails
            {
                Status = 403,
                Title = mfa ? "Autenticação multifator obrigatória" : "Acesso negado",
                Type = mfa ? PermissionHandler.MfaRequiredReason : "forbidden",
                Detail = mfa ? "Configure o autenticador em /api/v1/auth/manage/2fa e entre novamente com o código." : null
            }, options: null, contentType: "application/problem+json");
            return;
        }
        await _default.HandleAsync(next, ctx, policy, result);
    }
}

public static class AuthorizationSetup
{
    public static IServiceCollection AddBimAuthorization(this IServiceCollection services)
    {
        services.AddSingleton<IAuthorizationHandler, PermissionHandler>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, ProblemAuthorizationResultHandler>();
        var builder = services.AddAuthorizationBuilder();
        foreach (var p in Permissions.All)
            builder.AddPolicy(p, policy => policy.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(p)));
        return services;
    }

    public static Actor ToActor(this HttpContext http)
        => new(http.User.Identity?.Name ?? "anonymous", http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null,
            http.User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList());
}
