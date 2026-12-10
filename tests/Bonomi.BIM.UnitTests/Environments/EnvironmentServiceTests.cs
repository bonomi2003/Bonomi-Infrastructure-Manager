using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Environments;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Contracts.Environments;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Environments;
using Bonomi.BIM.UnitTests.Application;

namespace Bonomi.BIM.UnitTests.Environments;

/// <summary>Projetos e ambientes (SDD §19.1, EP03, RF009, RF015, RNF013).</summary>
public class EnvironmentServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly Actor Admin = new("admin@bonomi", "10.0.0.5");
    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryAuditLog _audit = new();
    private readonly InMemoryEnvironmentRepository _repo = new();
    private readonly InMemoryServerRepository _servers = new();
    private readonly EnvironmentService _sut;

    public EnvironmentServiceTests() => _sut = new EnvironmentService(_repo, _audit, _clock);

    [Fact]
    public void Default_environment_keeps_the_id_the_panel_already_used()
    {
        Assert.Equal(Guid.Parse("00000000-0000-0000-0000-00000000001a"), DefaultEnvironment.EnvironmentId);
        Assert.Equal("Fiado Digital", DefaultEnvironment.ProjectName);
        Assert.Equal("Produção", DefaultEnvironment.EnvironmentName);
    }

    [Theory]
    [InlineData("", "Bonomi")]
    [InlineData("  ", "Bonomi")]
    public void Project_requires_a_name(string name, string company)
        => Assert.Throws<DomainException>(() => Project.Create(name, company, null, Now));

    [Fact]
    public async Task Creates_project_and_environment_and_audits()
    {
        var p = await _sut.CreateProjectAsync(new SaveProjectRequest("Loja Online", "Bonomi Sistemas", null), Admin, default);
        var e = await _sut.CreateEnvironmentAsync(new SaveEnvironmentRequest(p.Id, "Homologação", "Staging", "VPS de testes"), Admin, default);

        Assert.Equal("Homologação", e.Name);
        Assert.Equal("Staging", e.Kind);
        Assert.Equal("Loja Online", e.ProjectName);
        var list = await _sut.ListProjectsAsync(default);
        Assert.Contains(list, x => x.Name == "Loja Online" && x.Environments.Any(y => y.Id == e.Id));
        Assert.Equal(["project.create", "environment.create"], _audit.Entries.Select(a => a.Action));
    }

    [Fact]
    public async Task Project_name_is_unique()
    {
        await _sut.CreateProjectAsync(new SaveProjectRequest("Loja", "Bonomi", null), Admin, default);
        await Assert.ThrowsAsync<ConflictException>(() => _sut.CreateProjectAsync(new SaveProjectRequest(" loja ", "Bonomi", null), Admin, default));
    }

    [Fact]
    public async Task Environment_name_is_unique_within_its_project_only()
    {
        var a = await _sut.CreateProjectAsync(new SaveProjectRequest("A", "Bonomi", null), Admin, default);
        var b = await _sut.CreateProjectAsync(new SaveProjectRequest("B", "Bonomi", null), Admin, default);
        await _sut.CreateEnvironmentAsync(new SaveEnvironmentRequest(a.Id, "Produção", "Production", null), Admin, default);

        await _sut.CreateEnvironmentAsync(new SaveEnvironmentRequest(b.Id, "Produção", "Production", null), Admin, default);
        await Assert.ThrowsAsync<ConflictException>(() =>
            _sut.CreateEnvironmentAsync(new SaveEnvironmentRequest(a.Id, "produção", "Production", null), Admin, default));
    }

    [Fact]
    public async Task Environment_needs_an_existing_project_and_a_known_kind()
    {
        await Assert.ThrowsAsync<NotFoundException>(() =>
            _sut.CreateEnvironmentAsync(new SaveEnvironmentRequest(Guid.NewGuid(), "X", "Production", null), Admin, default));
        var p = await _sut.CreateProjectAsync(new SaveProjectRequest("P", "Bonomi", null), Admin, default);
        await Assert.ThrowsAsync<DomainException>(() =>
            _sut.CreateEnvironmentAsync(new SaveEnvironmentRequest(p.Id, "X", "Lua", null), Admin, default));
    }

    [Fact]
    public async Task Environment_in_use_cannot_be_deleted()
    {
        var p = await _sut.CreateProjectAsync(new SaveProjectRequest("P", "Bonomi", null), Admin, default);
        var e = await _sut.CreateEnvironmentAsync(new SaveEnvironmentRequest(p.Id, "Dev", "Development", null), Admin, default);
        _repo.Usage[e.Id] = (1, 0);

        await Assert.ThrowsAsync<ConflictException>(() => _sut.DeleteEnvironmentAsync(e.Id, Admin, default));

        _repo.Usage[e.Id] = (0, 0);
        await _sut.DeleteEnvironmentAsync(e.Id, Admin, default);
        Assert.DoesNotContain(await _sut.ListEnvironmentsAsync(default), x => x.Id == e.Id);
        Assert.Contains(_audit.Entries, a => a.Action == "environment.delete");
    }

    [Fact]
    public async Task Updates_environment_name_and_kind()
    {
        var p = await _sut.CreateProjectAsync(new SaveProjectRequest("P", "Bonomi", null), Admin, default);
        var e = await _sut.CreateEnvironmentAsync(new SaveEnvironmentRequest(p.Id, "Dev", "Development", null), Admin, default);

        var u = await _sut.UpdateEnvironmentAsync(e.Id, new SaveEnvironmentRequest(p.Id, "Homologação", "Staging", "x"), Admin, default);

        Assert.Equal(("Homologação", "Staging", "x"), (u.Name, u.Kind, u.Description));
    }

    [Fact, Trait("Req", "RF015")]
    public async Task Server_with_unknown_environment_is_refused()
    {
        var servers = new ServerService(_servers, _audit, _clock, environments: _sut);
        var p = await _sut.CreateProjectAsync(new SaveProjectRequest("P", "Bonomi", null), Admin, default);
        var e = await _sut.CreateEnvironmentAsync(new SaveEnvironmentRequest(p.Id, "Prod", "Production", null), Admin, default);

        await Assert.ThrowsAsync<DomainException>(() => servers.RegisterAsync(
            new CreateServerRequest("APP-01", null, "10.0.0.1", null, Guid.NewGuid(), null, null, null), Admin, default));
        var ok = await servers.RegisterAsync(new CreateServerRequest("APP-01", null, "10.0.0.1", null, e.Id, null, null, null), Admin, default);
        Assert.Equal(e.Id, ok.Server.EnvironmentId);
    }
}

internal sealed class InMemoryEnvironmentRepository : IEnvironmentRepository
{
    public List<Project> Projects { get; } = new();
    public List<ProjectEnvironment> Environments { get; } = new();
    public Dictionary<Guid, (int Servers, int Applications)> Usage { get; } = new();

    public Task<IReadOnlyList<Project>> ListProjectsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Project>>(Projects.ToList());
    public Task<Project?> GetProjectAsync(Guid id, CancellationToken ct) => Task.FromResult(Projects.FirstOrDefault(p => p.Id == id));
    public Task AddProjectAsync(Project p, CancellationToken ct) { Projects.Add(p); return Task.CompletedTask; }
    public Task<IReadOnlyList<ProjectEnvironment>> ListEnvironmentsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProjectEnvironment>>(Environments.ToList());
    public Task<ProjectEnvironment?> GetEnvironmentAsync(Guid id, CancellationToken ct) => Task.FromResult(Environments.FirstOrDefault(e => e.Id == id));
    public Task AddEnvironmentAsync(ProjectEnvironment e, CancellationToken ct) { Environments.Add(e); return Task.CompletedTask; }
    public Task RemoveEnvironmentAsync(ProjectEnvironment e, CancellationToken ct) { Environments.Remove(e); return Task.CompletedTask; }
    public Task<IReadOnlyDictionary<Guid, (int Servers, int Applications)>> CountUsageAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<Guid, (int, int)>>(Usage.ToDictionary());
    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
}
