using Bonomi.BIM.Domain;
using Bonomi.BIM.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;

namespace Bonomi.BIM.Api.Security;

/// <summary>Cria os perfis e, se não houver usuários, o primeiro SuperAdmin a partir de Bootstrap:AdminEmail/AdminPassword.</summary>
internal static class IdentityBootstrap
{
    public static async Task RunAsync(IServiceProvider sp, IConfiguration config, ILogger logger)
    {
        var roles = sp.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var role in Enum.GetNames<AccessRole>())
            if (!await roles.RoleExistsAsync(role))
                await roles.CreateAsync(new IdentityRole<Guid>(role) { Id = Guid.CreateVersion7() });

        var users = sp.GetRequiredService<UserManager<BimUser>>();
        if (users.Users.Any()) return;

        var email = config["Bootstrap:AdminEmail"];
        var password = config["Bootstrap:AdminPassword"];
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            logger.LogWarning("Nenhum usuário cadastrado. Defina Bootstrap__AdminEmail e Bootstrap__AdminPassword para criar o primeiro SuperAdmin.");
            return;
        }

        var admin = new BimUser { Id = Guid.CreateVersion7(), UserName = email, Email = email, EmailConfirmed = true, CreatedAt = DateTimeOffset.UtcNow };
        var created = await users.CreateAsync(admin, password);
        if (!created.Succeeded)
            throw new InvalidOperationException("Falha ao criar SuperAdmin inicial: " + string.Join("; ", created.Errors.Select(e => e.Description)));
        await users.AddToRoleAsync(admin, nameof(AccessRole.SuperAdmin));
        logger.LogInformation("SuperAdmin inicial {Email} criado.", email);
    }
}
