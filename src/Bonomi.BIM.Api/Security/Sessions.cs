using System.Collections.Concurrent;
using System.Security.Claims;
using Bonomi.BIM.Application.Failover;
using Bonomi.BIM.Infrastructure.Identity;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Bonomi.BIM.Api.Security;

/// <summary>Conta desativada não entra (SDD §40, D81).</summary>
internal sealed class BimSignInManager(UserManager<BimUser> users, IHttpContextAccessor http, IUserClaimsPrincipalFactory<BimUser> claims,
    IOptions<IdentityOptions> options, ILogger<SignInManager<BimUser>> logger, IAuthenticationSchemeProvider schemes, IUserConfirmation<BimUser> confirmation)
    : SignInManager<BimUser>(users, http, claims, options, logger, schemes, confirmation)
{
    public override async Task<bool> CanSignInAsync(BimUser user) => !user.IsDisabled && await base.CanSignInAsync(user);
}

/// <summary>Põe no token a versão de acesso da conta (D83).</summary>
internal sealed class BimClaimsFactory(UserManager<BimUser> users, RoleManager<IdentityRole<Guid>> roles, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<BimUser, IdentityRole<Guid>>(users, roles, options)
{
    public const string VersionClaim = "bim:access-version";

    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(BimUser user)
    {
        var id = await base.GenerateClaimsAsync(user);
        id.AddClaim(new Claim(VersionClaim, user.AccessVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return id;
    }
}

internal static class SessionMiddleware
{
    /// <summary>
    /// D83: recusa o token de conta desativada ou de versão antiga. D84: com MFA ativo, a rota do Identity que devolve a
    /// chave TOTP fica fechada.
    /// </summary>
    public static IApplicationBuilder UseBimSessions(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        if (ctx.User.Identity?.IsAuthenticated == true && Guid.TryParse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
        {
            var db = ctx.RequestServices.GetRequiredService<BimDbContext>();
            var user = await db.Users.AsNoTracking().Where(u => u.Id == id)
                .Select(u => new { u.IsDisabled, u.AccessVersion, u.TwoFactorEnabled }).FirstOrDefaultAsync(ctx.RequestAborted);
            _ = int.TryParse(ctx.User.FindFirstValue(BimClaimsFactory.VersionClaim), out var version); // sem a claim: 0
            if (user is null || user.IsDisabled || user.AccessVersion != version)
            {
                await ProblemAsync(ctx, StatusCodes.Status401Unauthorized, "Sessão encerrada", "Entre novamente.");
                return;
            }
            if (user.TwoFactorEnabled && (ctx.Request.Path.Value ?? "").TrimEnd('/').Equals("/api/v1/auth/manage/2fa", StringComparison.OrdinalIgnoreCase))
            {
                await ProblemAsync(ctx, StatusCodes.Status403Forbidden, "Operação não permitida", "O MFA já está ativo. Para trocar o autenticador, use Meus dados.");
                return;
            }
        }
        await next();
    });

    private static Task ProblemAsync(HttpContext ctx, int status, string title, string detail)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new ProblemDetails { Status = status, Title = title, Detail = detail }, options: null, contentType: "application/problem+json");
    }
}

/// <summary>Códigos TOTP já usados numa confirmação (SDD §39, D80). Em memória: a API roda em uma instância.</summary>
internal sealed class UsedMfaCodes
{
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10); // bem acima da janela aceita pelo TOTP
    private readonly ConcurrentDictionary<(Guid, string), DateTimeOffset> _used = new();

    public bool TryUse(Guid user, string code, DateTimeOffset now)
    {
        foreach (var (k, at) in _used) if (now - at > Keep) _used.TryRemove(k, out _);
        return _used.TryAdd((user, code), now);
    }
}

internal sealed class OperatorMfa(UserManager<BimUser> users, UsedMfaCodes used, Bonomi.BIM.Application.Abstractions.IClock clock) : IOperatorMfa
{
    public async Task<MfaConfirmation> ConfirmAsync(Guid userId, string code, CancellationToken ct)
    {
        if (await users.FindByIdAsync(userId.ToString()) is not { TwoFactorEnabled: true, IsDisabled: false } user) return MfaConfirmation.NotEnrolled;
        if (await users.IsLockedOutAsync(user)) return MfaConfirmation.LockedOut;
        var clean = code.Replace(" ", "");
        // Só dígitos ASCII: outra grafia do mesmo número passaria pelo registro de códigos usados.
        if (clean.Length != 6 || !clean.All(char.IsAsciiDigit)
            || !await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, clean))
        {
            await users.AccessFailedAsync(user);
            return MfaConfirmation.Invalid;
        }
        return used.TryUse(userId, clean, clock.UtcNow) ? MfaConfirmation.Confirmed : MfaConfirmation.AlreadyUsed;
    }
}

/// <summary>Mensagens do Identity que chegam à tela, em português.</summary>
internal sealed class PortugueseIdentityErrors : IdentityErrorDescriber
{
    private static IdentityError E(string code, string text) => new() { Code = code, Description = text };
    public override IdentityError DuplicateEmail(string email) => E(nameof(DuplicateEmail), $"O e-mail {email} já está em uso.");
    public override IdentityError DuplicateUserName(string userName) => E(nameof(DuplicateUserName), $"O e-mail {userName} já está em uso.");
    public override IdentityError InvalidEmail(string? email) => E(nameof(InvalidEmail), "E-mail inválido.");
    public override IdentityError InvalidUserName(string? userName) => E(nameof(InvalidUserName), "E-mail inválido: use letras sem acento, números e . _ - + @.");
    public override IdentityError PasswordTooShort(int length) => E(nameof(PasswordTooShort), $"A senha precisa de ao menos {length} caracteres.");
    public override IdentityError PasswordRequiresDigit() => E(nameof(PasswordRequiresDigit), "A senha precisa de um número.");
    public override IdentityError PasswordRequiresLower() => E(nameof(PasswordRequiresLower), "A senha precisa de uma letra minúscula.");
    public override IdentityError PasswordRequiresUpper() => E(nameof(PasswordRequiresUpper), "A senha precisa de uma letra maiúscula.");
    public override IdentityError PasswordRequiresNonAlphanumeric() => E(nameof(PasswordRequiresNonAlphanumeric), "A senha precisa de um símbolo.");
    public override IdentityError ConcurrencyFailure() => E(nameof(ConcurrencyFailure), "Os dados mudaram enquanto você editava. Tente de novo.");
}
