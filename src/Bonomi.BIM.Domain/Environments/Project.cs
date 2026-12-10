namespace Bonomi.BIM.Domain.Environments;

public enum EnvironmentKind { Production, Staging, Development }

/// <summary>Produto ou sistema atendido pelo BIM (SDD §19.1). O Fiado Digital é o primeiro.</summary>
public sealed class Project
{
    private Project() { }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = "";
    public string Company { get; private set; } = "";
    public string? Description { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public static Project Create(string name, string? company, string? description, DateTimeOffset now, Guid? id = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("Nome do projeto é obrigatório.");
        return new Project
        {
            Id = id ?? Guid.CreateVersion7(now), Name = name.Trim(), Company = string.IsNullOrWhiteSpace(company) ? "" : company.Trim(),
            Description = Clean(description), CreatedAt = now
        };
    }

    internal static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>Ambiente de um projeto (produção, homologação, desenvolvimento). Servidores e aplicações pertencem a um.</summary>
public sealed class ProjectEnvironment
{
    private ProjectEnvironment() { }

    public Guid Id { get; private set; }
    public Guid ProjectId { get; private set; }
    public string Name { get; private set; } = "";
    public EnvironmentKind Kind { get; private set; }
    public string? Description { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public static ProjectEnvironment Create(Guid projectId, string name, string kind, string? description, DateTimeOffset now, Guid? id = null)
    {
        var e = new ProjectEnvironment { Id = id ?? Guid.CreateVersion7(now), ProjectId = projectId, CreatedAt = now };
        e.Update(name, kind, description);
        return e;
    }

    public void Update(string name, string kind, string? description)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("Nome do ambiente é obrigatório.");
        if (!Enum.TryParse<EnvironmentKind>(kind, ignoreCase: true, out var k) || !Enum.IsDefined(k))
            throw new DomainException($"Tipo de ambiente inválido: {kind}. Use Production, Staging ou Development.");
        Name = name.Trim();
        Kind = k;
        Description = Project.Clean(description);
    }
}

/// <summary>
/// Ambiente semeado pela migração: o painel e o laboratório usavam este id fixo antes do cadastro existir (SDD §19.1).
/// </summary>
public static class DefaultEnvironment
{
    public static readonly Guid ProjectId = Guid.Parse("00000000-0000-0000-0000-000000000019");
    public static readonly Guid EnvironmentId = Guid.Parse("00000000-0000-0000-0000-00000000001a");
    public const string ProjectName = "Fiado Digital";
    public const string EnvironmentName = "Produção";
}
