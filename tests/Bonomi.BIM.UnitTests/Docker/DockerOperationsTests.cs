using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Docker;

namespace Bonomi.BIM.UnitTests.Docker;

/// <summary>Sprint 14 (SDD §24): reinícios em loop, edição de limites e stacks do Compose.</summary>
[Trait("Module", "MOD-04")]
public class DockerOperationsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Server = Guid.NewGuid();

    private static ContainerSnapshot Snap(char id, string name = "api", string state = "running", int restarts = 0, string? project = null,
        string? service = null)
        => new(new string(id, 64), name, "img:1", state, "Up", Now, 1, 1,
            new ContainerDetails(restarts, "always", project, service, "0.0.0.0:8080->80/tcp", "lab_default", "volume:dados->/data", 1.5, 512L * 1024 * 1024));

    private static DockerContainer Container(ContainerSnapshot s) => DockerInventory.Reconcile(Server, [], [s], Now).Added.Single();

    [Fact, Trait("Req", "RF041")]
    public void Inventory_keeps_the_inspect_details()
    {
        var c = Container(Snap('a', project: "fiado", service: "api"));

        Assert.Equal("always", c.RestartPolicy);
        Assert.Equal("fiado", c.ComposeProject);
        Assert.Equal("api", c.ComposeService);
        Assert.Equal("0.0.0.0:8080->80/tcp", c.Ports);
        Assert.Equal("lab_default", c.Networks);
        Assert.Equal("volume:dados->/data", c.Mounts);
        Assert.Equal(1.5, c.CpuLimit);
        Assert.Equal(512L * 1024 * 1024, c.MemoryLimitBytes);
        Assert.False(c.IsRestartLooping);
    }

    [Fact, Trait("Req", "RF042")]
    public void Three_restarts_within_ten_minutes_is_a_loop()
    {
        var c = Container(Snap('a', restarts: 5));
        DockerInventory.Reconcile(Server, [c], [Snap('a', restarts: 7)], Now.AddMinutes(2));
        Assert.Equal(2, c.RestartsInWindow);
        Assert.False(c.IsRestartLooping);

        DockerInventory.Reconcile(Server, [c], [Snap('a', restarts: 8)], Now.AddMinutes(4));
        Assert.Equal(3, c.RestartsInWindow);
        Assert.True(c.IsRestartLooping);
    }

    [Fact, Trait("Req", "RF042")]
    public void The_window_restarts_after_ten_minutes()
    {
        var c = Container(Snap('a', restarts: 0));
        DockerInventory.Reconcile(Server, [c], [Snap('a', restarts: 4)], Now.AddMinutes(5));
        Assert.True(c.IsRestartLooping);

        DockerInventory.Reconcile(Server, [c], [Snap('a', restarts: 4)], Now.AddMinutes(11));
        Assert.Equal(0, c.RestartsInWindow);
        Assert.False(c.IsRestartLooping);
    }

    [Fact, Trait("Req", "RF042")]
    public void Restarting_state_is_a_loop_and_a_recreated_container_does_not_count_negative()
    {
        var c = Container(Snap('a', state: "restarting", restarts: 9));
        Assert.True(c.IsRestartLooping);

        DockerInventory.Reconcile(Server, [c], [Snap('a', restarts: 0)], Now.AddMinutes(1));
        Assert.Equal(0, c.RestartsInWindow);
        Assert.False(c.IsRestartLooping);
    }

    [Fact]
    public void Old_agent_without_details_still_reports()
    {
        var c = Container(new ContainerSnapshot(new string('b', 64), "x", "img", "running", "Up", Now, null, null));
        Assert.Null(c.RestartCount);
        Assert.Null(c.ComposeProject);
        Assert.False(c.IsRestartLooping);
    }

    [Theory, Trait("Req", "RF044")]
    [InlineData(1.5, 512, "unless-stopped", "unless-stopped", 0)]
    [InlineData(null, null, "on-failure:5", "on-failure", 5)]
    [InlineData(0.01, 6, "no", "no", 0)]
    public void Settings_accept_valid_values(double? cpus, int? memoryMb, string policy, string name, int retries)
    {
        var s = ContainerSettings.Create(cpus, memoryMb, policy);
        Assert.Equal(cpus, s.Cpus);
        Assert.Equal(memoryMb is { } mb ? mb * 1024L * 1024 : null, s.MemoryBytes);
        Assert.Equal(name, s.RestartPolicy);
        Assert.Equal(retries, s.MaxRetries);
    }

    [Theory, Trait("Req", "RF044")]
    [InlineData(0.0, null, null)]
    [InlineData(65.0, null, null)]
    [InlineData(null, 5, null)]
    [InlineData(null, 2_000_000, null)]
    [InlineData(null, null, "sometimes")]
    [InlineData(null, null, "always:3")]
    [InlineData(null, null, "on-failure:-1")]
    [InlineData(null, null, null)]
    public void Settings_reject_invalid_or_empty_changes(double? cpus, int? memoryMb, string? policy)
        => Assert.Throws<DomainException>(() => ContainerSettings.Create(cpus, memoryMb, policy));

    [Fact, Trait("Req", "RF043")]
    public void Stacks_group_by_compose_project_and_pick_eligible_containers()
    {
        var api = Container(Snap('a', "fiado-api-1", project: "fiado", service: "api"));
        var worker = Container(Snap('b', "fiado-worker-1", "exited", project: "fiado", service: "worker"));
        var loose = Container(Snap('c', "avulso"));

        var stacks = DockerStacks.Group([api, worker, loose]);

        var fiado = Assert.Single(stacks);
        Assert.Equal("fiado", fiado.Project);
        Assert.Equal(["fiado-api-1", "fiado-worker-1"], fiado.Containers.Select(c => c.Name));
        Assert.Equal("Partial", fiado.State);
        Assert.Equal([worker], DockerStacks.Eligible(fiado, ContainerAction.Start));
        Assert.Equal([api], DockerStacks.Eligible(fiado, ContainerAction.Stop));
        Assert.Equal(2, DockerStacks.Eligible(fiado, ContainerAction.Restart).Count);
        Assert.Throws<DomainException>(() => DockerStacks.Eligible(fiado, ContainerAction.Remove));
    }
}
