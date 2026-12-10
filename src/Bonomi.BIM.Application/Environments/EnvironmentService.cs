using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Contracts.Environments;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Environments;

namespace Bonomi.BIM.Application.Environments;

public interface IEnvironmentRepository
{
    Task<IReadOnlyList<Project>> ListProjectsAsync(CancellationToken ct);
    Task<Project?> GetProjectAsync(Guid id, CancellationToken ct);
    Task AddProjectAsync(Project project, CancellationToken ct);
    Task<IReadOnlyList<ProjectEnvironment>> ListEnvironmentsAsync(CancellationToken ct);
    Task<ProjectEnvironment?> GetEnvironmentAsync(Guid id, CancellationToken ct);
    Task AddEnvironmentAsync(ProjectEnvironment environment, CancellationToken ct);
    Task RemoveEnvironmentAsync(ProjectEnvironment environment, CancellationToken ct);
    /// <summary>Servidores e aplicações por ambiente.</summary>
    Task<IReadOnlyDictionary<Guid, (int Servers, int Applications)>> CountUsageAsync(CancellationToken ct);
    Task SaveChangesAsync(CancellationToken ct);
}

/// <summary>Verificação usada pelos cadastros de servidores e aplicações (RF015).</summary>
public interface IEnvironmentDirectory
{
    Task EnsureExistsAsync(Guid environmentId, CancellationToken ct);
}

/// <summary>Projetos e ambientes (SDD §19.1, EP03).</summary>
public sealed class EnvironmentService(IEnvironmentRepository repository, IAuditLog audit, IClock clock) : IEnvironmentDirectory
{
    public async Task<IReadOnlyList<ProjectDto>> ListProjectsAsync(CancellationToken ct)
    {
        var envs = await ListEnvironmentsAsync(ct);
        return (await repository.ListProjectsAsync(ct)).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(p => new ProjectDto(p.Id, p.Name, p.Company, p.Description, envs.Where(e => e.ProjectId == p.Id).ToList())).ToList();
    }

    public async Task<IReadOnlyList<EnvironmentDto>> ListEnvironmentsAsync(CancellationToken ct)
    {
        var projects = (await repository.ListProjectsAsync(ct)).ToDictionary(p => p.Id);
        var usage = await repository.CountUsageAsync(ct);
        return (await repository.ListEnvironmentsAsync(ct))
            .Select(e => ToDto(e, projects.GetValueOrDefault(e.ProjectId), usage))
            .OrderBy(e => e.ProjectName, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Kind).ThenBy(e => e.Name).ToList();
    }

    public async Task<ProjectDto> CreateProjectAsync(SaveProjectRequest r, Actor actor, CancellationToken ct)
    {
        var project = Project.Create(r.Name, r.Company, r.Description, clock.UtcNow);
        if ((await repository.ListProjectsAsync(ct)).Any(p => Same(p.Name, project.Name)))
            throw new ConflictException($"Já existe um projeto chamado {project.Name}.");
        await repository.AddProjectAsync(project, ct);
        await AuditAsync(actor, "project.create", $"project/{project.Id}", $"name={project.Name}", ct);
        await repository.SaveChangesAsync(ct);
        return new ProjectDto(project.Id, project.Name, project.Company, project.Description, []);
    }

    public async Task<EnvironmentDto> CreateEnvironmentAsync(SaveEnvironmentRequest r, Actor actor, CancellationToken ct)
    {
        var project = await repository.GetProjectAsync(r.ProjectId, ct) ?? throw new NotFoundException("Projeto não encontrado.");
        var env = ProjectEnvironment.Create(project.Id, r.Name, r.Kind, r.Description, clock.UtcNow);
        await EnsureUniqueAsync(env, ct);
        await repository.AddEnvironmentAsync(env, ct);
        await AuditAsync(actor, "environment.create", $"environment/{env.Id}", $"project={project.Name} name={env.Name} kind={env.Kind}", ct);
        await repository.SaveChangesAsync(ct);
        return ToDto(env, project, await repository.CountUsageAsync(ct));
    }

    public async Task<EnvironmentDto> UpdateEnvironmentAsync(Guid id, SaveEnvironmentRequest r, Actor actor, CancellationToken ct)
    {
        var env = await repository.GetEnvironmentAsync(id, ct) ?? throw new NotFoundException("Ambiente não encontrado.");
        env.Update(r.Name, r.Kind, r.Description);
        await EnsureUniqueAsync(env, ct);
        await AuditAsync(actor, "environment.update", $"environment/{env.Id}", $"name={env.Name} kind={env.Kind}", ct);
        await repository.SaveChangesAsync(ct);
        return ToDto(env, await repository.GetProjectAsync(env.ProjectId, ct), await repository.CountUsageAsync(ct));
    }

    public async Task DeleteEnvironmentAsync(Guid id, Actor actor, CancellationToken ct)
    {
        var env = await repository.GetEnvironmentAsync(id, ct) ?? throw new NotFoundException("Ambiente não encontrado.");
        var (servers, apps) = (await repository.CountUsageAsync(ct)).GetValueOrDefault(id);
        if (servers + apps > 0)
            throw new ConflictException($"O ambiente {env.Name} tem {servers} servidor(es) e {apps} aplicação(ões); mova-os antes de excluir.");
        await repository.RemoveEnvironmentAsync(env, ct);
        await AuditAsync(actor, "environment.delete", $"environment/{env.Id}", $"name={env.Name}", ct);
        await repository.SaveChangesAsync(ct);
    }

    public async Task EnsureExistsAsync(Guid environmentId, CancellationToken ct)
    {
        if (await repository.GetEnvironmentAsync(environmentId, ct) is null)
            throw new DomainException("Ambiente não cadastrado. Cadastre-o em Configurações → Ambientes.");
    }

    private async Task EnsureUniqueAsync(ProjectEnvironment env, CancellationToken ct)
    {
        if ((await repository.ListEnvironmentsAsync(ct)).Any(e => e.Id != env.Id && e.ProjectId == env.ProjectId && Same(e.Name, env.Name)))
            throw new ConflictException($"O projeto já tem um ambiente chamado {env.Name}.");
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.CurrentCultureIgnoreCase);

    private static EnvironmentDto ToDto(ProjectEnvironment e, Project? p, IReadOnlyDictionary<Guid, (int Servers, int Applications)> usage)
    {
        var (servers, apps) = usage.GetValueOrDefault(e.Id);
        return new EnvironmentDto(e.Id, e.ProjectId, p?.Name ?? "", e.Name, e.Kind.ToString(), e.Description, servers, apps);
    }

    private Task AuditAsync(Actor actor, string action, string target, string details, CancellationToken ct)
        => audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, action, target, "Success", details, clock.UtcNow), ct);
}
