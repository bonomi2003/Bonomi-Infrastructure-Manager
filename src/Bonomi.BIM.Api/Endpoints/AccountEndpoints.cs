using Bonomi.BIM.Api.Security;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Contracts.Users;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Audit;
using Bonomi.BIM.Infrastructure.Identity;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;

namespace Bonomi.BIM.Api.Endpoints;

/// <summary>Administração de usuários e "Meus dados" (SDD §40).</summary>
internal static partial class UserEndpoints
{
    private const int MaxName = 100;

    private static void MapAccountEndpoints(RouteGroupBuilder g)
    {
        // ---- Administração (D81) ----
        var admin = g.MapGroup("/{id:guid}").RequireAuthorization(Permissions.UsersManage);
        admin.MapPut("/", async (Guid id, UpdateUserRequest req, AccountContext c) =>
        {
            var user = await c.OtherUserAsync(id);
            if (req.Roles is not { Count: > 0 } || req.Roles.Any(r => !RolePermissions.IsKnownRole(r))) throw new DomainException("Escolha ao menos um perfil válido.");
            var current = await c.Users.GetRolesAsync(user);
            var add = req.Roles.Except(current).ToList();
            var remove = current.Except(req.Roles).ToList();
            user.DisplayName = Name(req.DisplayName);
            // A versão muda antes dos perfis: se algo falhar no meio, nenhuma sessão antiga sobrevive.
            if (add.Count + remove.Count > 0) await c.EndSessionsAsync(user); else Check(await c.Users.UpdateAsync(user));
            if (remove.Count > 0) Check(await c.Users.RemoveFromRolesAsync(user, remove));
            if (add.Count > 0) Check(await c.Users.AddToRolesAsync(user, add));
            await c.AuditAsync("user.update", user, $"email={user.Email} perfis={string.Join(',', req.Roles)}");
            return Results.Ok(await ToDtoAsync(c.Users, user));
        });
        admin.MapPost("/disable", (Guid id, AccountContext c) => SetDisabledAsync(id, true, c));
        admin.MapPost("/enable", (Guid id, AccountContext c) => SetDisabledAsync(id, false, c));
        admin.MapPost("/password", async (Guid id, SetPasswordRequest req, AccountContext c) =>
        {
            var user = await c.OtherUserAsync(id);
            await c.SetPasswordAsync(user, req.NewPassword);
            Check(await c.Users.SetLockoutEndDateAsync(user, null));
            await c.EndSessionsAsync(user);
            await c.AuditAsync("user.password.reset", user, $"email={user.Email}");
            return Results.NoContent();
        });
        admin.MapPost("/mfa/reset", async (Guid id, AccountContext c) =>
        {
            var user = await c.OtherUserAsync(id);
            await c.ResetMfaAsync(user);
            await c.AuditAsync("user.mfa.reset", user, $"email={user.Email}");
            return Results.NoContent();
        });

        // ---- Meus dados (D82) ----
        var me = g.MapGroup("/me").RequireAuthorization();
        me.MapPut("/", async (UpdateMeRequest req, AccountContext c) =>
        {
            var user = await c.CurrentAsync();
            user.DisplayName = Name(req.DisplayName);
            Check(await c.Users.UpdateAsync(user));
            await c.AuditAsync("user.name.change", user, null);
            return Results.NoContent();
        });
        me.MapPost("/email", async (ChangeEmailRequest req, AccountContext c) =>
        {
            var user = await c.CurrentAsync();
            await c.RequirePasswordAsync(user, req.CurrentPassword, "user.email.change");
            var (old, email) = (user.Email, (req.NewEmail ?? "").Trim());
            // E-mail e login mudam juntos, numa gravação só.
            (user.Email, user.UserName, user.EmailConfirmed) = (email, email, true);
            await c.EndSessionsAsync(user);
            await c.AuditAsync("user.email.change", user, $"de={old} para={email}");
            return Results.NoContent();
        });
        me.MapPost("/password", async (ChangePasswordRequest req, AccountContext c) =>
        {
            var user = await c.CurrentAsync();
            await c.RequirePasswordAsync(user, req.CurrentPassword, "user.password.change");
            await c.SetPasswordAsync(user, req.NewPassword);
            await c.EndSessionsAsync(user);
            await c.AuditAsync("user.password.change", user, null);
            return Results.NoContent();
        });
        me.MapPost("/mfa/reset", async (ResetMyMfaRequest req, AccountContext c) =>
        {
            var user = await c.CurrentAsync();
            if (!user.TwoFactorEnabled) throw new DomainException("O MFA não está ativo nesta conta.");
            await c.RequirePasswordAsync(user, req.CurrentPassword, "user.mfa.change");
            var code = (req.Code ?? "").Trim();
            if (!await c.Users.VerifyTwoFactorTokenAsync(user, c.Users.Options.Tokens.AuthenticatorTokenProvider, code.Replace(" ", ""))
                && !(await c.Users.RedeemTwoFactorRecoveryCodeAsync(user, code)).Succeeded)
                await c.RefuseAsync(user, "user.mfa.change", "Código do autenticador ou de recuperação inválido.");
            await c.ResetMfaAsync(user);
            await c.AuditAsync("user.mfa.change", user, null);
            return Results.NoContent();
        });
    }

    private static async Task<IResult> SetDisabledAsync(Guid id, bool disabled, AccountContext c)
    {
        var user = await c.OtherUserAsync(id);
        if (user.IsDisabled == disabled) return Results.NoContent();
        user.IsDisabled = disabled;
        await c.EndSessionsAsync(user);
        await c.AuditAsync(disabled ? "user.disable" : "user.enable", user, $"email={user.Email}");
        return Results.NoContent();
    }

    private static async Task<UserDto> ToDtoAsync(UserManager<BimUser> users, BimUser u)
        => new(u.Id, u.Email!, (await users.GetRolesAsync(u)).ToList(), u.TwoFactorEnabled, u.DisplayName, u.IsDisabled);

    private static string? Name(string? name)
    {
        var n = name?.Trim();
        if (n?.Length > MaxName) throw new DomainException($"Nome com mais de {MaxName} caracteres.");
        return string.IsNullOrEmpty(n) ? null : n;
    }

    internal static void Check(IdentityResult r)
    {
        if (!r.Succeeded) throw new DomainException(string.Join(" ", r.Errors.Select(e => e.Description).Distinct()));
    }
}

/// <summary>Operações de conta compartilhadas pelas rotas acima; uma por requisição.</summary>
internal sealed class AccountContext(UserManager<BimUser> users, IAuditLog audit, IClock clock, BimDbContext db, IHttpContextAccessor accessor)
{
    private HttpContext Http => accessor.HttpContext!;
    public UserManager<BimUser> Users => users;

    public async Task<BimUser> CurrentAsync()
        => await users.GetUserAsync(Http.User) ?? throw new NotFoundException("Usuário não encontrado.");

    /// <summary>As rotas de administração não valem para a própria conta: assim sempre sobra um SuperAdmin ativo.</summary>
    public async Task<BimUser> OtherUserAsync(Guid id)
    {
        if (Http.ToActor().UserId == id) throw new ConflictException("Use Meus dados para alterar a sua própria conta.");
        return await users.FindByIdAsync(id.ToString()) ?? throw new NotFoundException("Usuário não encontrado.");
    }

    public async Task RequirePasswordAsync(BimUser user, string? password, string action)
    {
        if (await users.IsLockedOutAsync(user)) throw new ForbiddenException("Conta bloqueada por excesso de tentativas. Tente de novo em 15 minutos.");
        if (!await users.CheckPasswordAsync(user, password ?? "")) await RefuseAsync(user, action, "Senha atual incorreta.");
    }

    /// <summary>Conta a falha para o bloqueio, audita e recusa.</summary>
    public async Task RefuseAsync(BimUser user, string action, string message)
    {
        await users.AccessFailedAsync(user);
        await AuditAsync(action, user, message, "Failed");
        throw new ForbiddenException(message);
    }

    public async Task SetPasswordAsync(BimUser user, string? password)
    {
        foreach (var v in users.PasswordValidators) UserEndpoints.Check(await v.ValidateAsync(users, user, password ?? ""));
        user.PasswordHash = users.PasswordHasher.HashPassword(user, password!);
    }

    public async Task ResetMfaAsync(BimUser user)
    {
        user.TwoFactorEnabled = false;
        await EndSessionsAsync(user);
        UserEndpoints.Check(await users.ResetAuthenticatorKeyAsync(user));
        await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 0);
    }

    /// <summary>Grava o usuário, encerra os tokens de acesso (versão) e os de renovação (carimbo de segurança). D83.</summary>
    public async Task EndSessionsAsync(BimUser user)
    {
        user.AccessVersion++;
        UserEndpoints.Check(await users.UpdateSecurityStampAsync(user));
    }

    public async Task AuditAsync(string action, BimUser user, string? details, string result = "Success")
    {
        var actor = Http.ToActor();
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, action, $"user/{user.Id}", result, details, clock.UtcNow), Http.RequestAborted);
        await db.SaveChangesAsync(Http.RequestAborted);
    }
}
