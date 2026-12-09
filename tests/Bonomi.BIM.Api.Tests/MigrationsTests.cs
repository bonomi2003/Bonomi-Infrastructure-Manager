using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bonomi.BIM.Api.Tests;

public class MigrationsTests
{
    /// <summary>Todo ajuste no modelo precisa de migração (o sprint 2 deixou passar as colunas do certificado do agente).</summary>
    [Fact]
    public void Model_has_no_pending_changes_against_the_migrations()
    {
        var options = new DbContextOptionsBuilder<BimDbContext>().UseNpgsql("Host=localhost;Database=none").Options;
        using var db = new BimDbContext(options);
        Assert.False(db.Database.HasPendingModelChanges(), "Gere uma migração: dotnet ef migrations add <Nome>.");
    }
}
