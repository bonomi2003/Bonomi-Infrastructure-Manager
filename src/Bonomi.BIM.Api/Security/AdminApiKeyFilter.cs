using System.Security.Cryptography;
using System.Text;
using Bonomi.BIM.Application.Abstractions;

namespace Bonomi.BIM.Api.Security;

/// <summary>
/// Incremento 1: proteção das rotas administrativas por chave (X-Api-Key, Security:AdminApiKey).
/// Falha fechada se a chave não estiver configurada. Será substituída por Identity/OIDC + MFA no sprint 2.
/// </summary>
internal sealed class AdminApiKeyFilter(IConfiguration config) : IEndpointFilter
{
    public const string Header = "X-Api-Key";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var expected = config["Security:AdminApiKey"];
        var provided = ctx.HttpContext.Request.Headers[Header].ToString();
        if (string.IsNullOrEmpty(expected) || !FixedTimeEquals(expected, provided))
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Não autenticado");
        return await next(ctx);
    }

    public static Actor ActorFrom(HttpContext ctx) => new("admin-api-key", ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown");

    private static bool FixedTimeEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));
}
