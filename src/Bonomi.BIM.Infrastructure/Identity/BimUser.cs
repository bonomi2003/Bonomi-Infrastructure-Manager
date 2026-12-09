using Microsoft.AspNetCore.Identity;

namespace Bonomi.BIM.Infrastructure.Identity;

/// <summary>Usuário do BIM (ASP.NET Core Identity, chave UUID).</summary>
public sealed class BimUser : IdentityUser<Guid>
{
    public DateTimeOffset CreatedAt { get; set; }
}
