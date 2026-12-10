using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Docker;

namespace Bonomi.BIM.UnitTests.Docker;

[Trait("Req", "RF035")]
public class DockerInventoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Server = Guid.NewGuid();
    private static string Hex(char c) => new(c, 64);

    private static ContainerSnapshot Snap(char id, string name = "api", string state = "running", string image = "fiado/api:1.4.2")
        => new(Hex(id), name, image, state, "Up 2 hours", Now.AddHours(-2), 12.5, 256 * 1024 * 1024);

    [Fact]
    public void First_report_adds_every_container()
    {
        var change = DockerInventory.Reconcile(Server, [], [Snap('a'), Snap('b', "sql")], Now);

        Assert.Equal(2, change.Added.Count);
        Assert.Empty(change.Removed);
        Assert.All(change.Added, c => Assert.Equal(Server, c.ServerId));
        Assert.Contains(change.Added, c => c.Name == "sql");
    }

    [Fact]
    public void Known_container_keeps_its_internal_id_and_gets_new_state()
    {
        var first = DockerInventory.Reconcile(Server, [], [Snap('a')], Now).Added.Single();
        var later = Now.AddSeconds(15);

        var change = DockerInventory.Reconcile(Server, [first], [Snap('a', state: "exited") with { Status = "Exited (0) 1 second ago" }], later);

        Assert.Empty(change.Added);
        Assert.Empty(change.Removed);
        Assert.Equal(ContainerState.Exited, first.State);
        Assert.Equal("Exited (0) 1 second ago", first.StatusText);
        Assert.Equal(later, first.ReportedAt);
    }

    [Fact]
    public void Container_missing_from_report_is_removed()
    {
        var existing = DockerInventory.Reconcile(Server, [], [Snap('a'), Snap('b')], Now).Added;

        var change = DockerInventory.Reconcile(Server, existing, [Snap('a')], Now);

        Assert.Equal(Hex('b'), Assert.Single(change.Removed).ContainerId);
    }

    [Theory]
    [InlineData("xyz")]
    [InlineData("abc123")]                       // curto demais
    [InlineData("abcdef012345; rm -rf /")]       // nunca vira URL
    public void Invalid_container_id_is_rejected(string id)
        => Assert.Throws<DomainException>(() => DockerInventory.Reconcile(Server, [], [Snap('a') with { ContainerId = id }], Now));

    [Fact]
    public void Short_ids_of_twelve_hex_chars_are_accepted_and_normalized_to_lowercase()
    {
        var added = DockerInventory.Reconcile(Server, [], [Snap('a') with { ContainerId = "ABCDEF012345" }], Now).Added.Single();
        Assert.Equal("abcdef012345", added.ContainerId);
    }

    [Fact]
    public void Report_above_limit_is_rejected()
    {
        var many = Enumerable.Range(0, DockerInventory.MaxContainersPerServer + 1)
            .Select(i => Snap('a') with { ContainerId = i.ToString("x12") }).ToList();
        Assert.Throws<DomainException>(() => DockerInventory.Reconcile(Server, [], many, Now));
    }

    [Theory]
    [InlineData("running", ContainerState.Running)]
    [InlineData("EXITED", ContainerState.Exited)]
    [InlineData("paused", ContainerState.Paused)]
    [InlineData("restarting", ContainerState.Restarting)]
    [InlineData("created", ContainerState.Created)]
    [InlineData("dead", ContainerState.Dead)]
    [InlineData("removing", ContainerState.Removing)]
    [InlineData("whatever", ContainerState.Unknown)]
    [InlineData(null, ContainerState.Unknown)]
    public void Docker_state_is_parsed(string? raw, ContainerState expected)
        => Assert.Equal(expected, ContainerStates.Parse(raw));

    [Fact]
    public void Long_name_and_image_are_truncated_and_negative_metrics_dropped()
    {
        var added = DockerInventory.Reconcile(Server, [],
            [Snap('a', name: new string('n', 400), image: new string('i', 600)) with { CpuPercent = -1, MemoryBytes = -5 }], Now).Added.Single();

        Assert.Equal(DockerContainer.MaxNameLength, added.Name.Length);
        Assert.Equal(DockerContainer.MaxImageLength, added.Image.Length);
        Assert.Null(added.CpuPercent);
        Assert.Null(added.MemoryBytes);
    }

    [Fact]
    public void Duplicate_ids_in_the_same_report_are_collapsed()
    {
        var change = DockerInventory.Reconcile(Server, [], [Snap('a'), Snap('a', name: "dup")], Now);
        Assert.Single(change.Added);
    }
}

[Trait("Req", "RF039")]
public class ContainerActionRulesTests
{
    [Theory]
    [InlineData(ContainerAction.Start, ContainerState.Created, true)]
    [InlineData(ContainerAction.Start, ContainerState.Exited, true)]
    [InlineData(ContainerAction.Start, ContainerState.Running, false)]
    [InlineData(ContainerAction.Start, ContainerState.Dead, false)]
    [InlineData(ContainerAction.Stop, ContainerState.Running, true)]
    [InlineData(ContainerAction.Stop, ContainerState.Paused, true)]
    [InlineData(ContainerAction.Stop, ContainerState.Restarting, true)]
    [InlineData(ContainerAction.Stop, ContainerState.Exited, false)]
    [InlineData(ContainerAction.Restart, ContainerState.Running, true)]
    [InlineData(ContainerAction.Restart, ContainerState.Exited, true)]
    [InlineData(ContainerAction.Restart, ContainerState.Paused, true)]
    [InlineData(ContainerAction.Restart, ContainerState.Created, true)]
    [InlineData(ContainerAction.Restart, ContainerState.Removing, false)]
    [InlineData(ContainerAction.Restart, ContainerState.Unknown, false)]
    [InlineData(ContainerAction.Remove, ContainerState.Exited, true)]
    [InlineData(ContainerAction.Remove, ContainerState.Created, true)]
    [InlineData(ContainerAction.Remove, ContainerState.Dead, true)]
    [InlineData(ContainerAction.Remove, ContainerState.Running, false)]
    [InlineData(ContainerAction.Remove, ContainerState.Paused, false)]
    [InlineData(ContainerAction.Remove, ContainerState.Restarting, false)]
    public void Action_is_allowed_only_from_compatible_states(ContainerAction action, ContainerState state, bool allowed)
        => Assert.Equal(allowed, ContainerActionRules.IsAllowed(action, state));

    [Theory]
    [InlineData(ContainerAction.Start, Bonomi.BIM.Domain.Agents.AgentCommandType.StartContainer, "docker.container.start")]
    [InlineData(ContainerAction.Stop, Bonomi.BIM.Domain.Agents.AgentCommandType.StopContainer, "docker.container.stop")]
    [InlineData(ContainerAction.Restart, Bonomi.BIM.Domain.Agents.AgentCommandType.RestartContainer, "docker.container.restart")]
    public void Action_maps_to_closed_command_type_and_audit_action(ContainerAction action, Bonomi.BIM.Domain.Agents.AgentCommandType type, string audit)
    {
        Assert.Equal(type, action.ToCommandType());
        Assert.Equal(audit, action.AuditAction());
        Assert.False(type.IsCritical());
    }
}
