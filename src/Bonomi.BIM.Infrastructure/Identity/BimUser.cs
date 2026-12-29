using Microsoft.AspNetCore.Identity;

namespace Bonomi.BIM.Infrastructure.Identity;

/// <summary>Usuário do BIM (ASP.NET Core Identity, chave UUID).</summary>
public sealed class BimUser : IdentityUser<Guid>
{
    public DateTimeOffset CreatedAt { get; set; }
    public string? DisplayName { get; set; }
    /// <summary>Conta desativada: não entra e as sessões abertas param (SDD §40, D81). Nunca é excluída, por causa da auditoria.</summary>
    public bool IsDisabled { get; set; }
    /// <summary>Vai no token; aumentar encerra todas as sessões abertas (D83).</summary>
    public int AccessVersion { get; set; }
}
