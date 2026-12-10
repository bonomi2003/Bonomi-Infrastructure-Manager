using Bonomi.BIM.Application;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Docker;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Docker;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Docker;

namespace Bonomi.BIM.UnitTests.Application;

/// <summary>Sprint 14 (SDD §24): logs, volumes/redes, edição, stacks e loop de reinício.</summary>
[Trait("Module", "MOD-04")]
public class DockerOperationsServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Actor Admin = new("devops@bonomi", "10.0.0.9");
    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _servers = new();
    private readonly InMemoryDockerRepository _docker = new();
    private readonly InMemoryAgentCommandRepository _commands = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly DockerService _sut;
    private readonly ServerService _serverService;

    public DockerOperationsServiceTests()
    {
        _serverService = new ServerService(_servers, _audit, _clock, new FakeCertificateAuthority(), _commands, null);
        _sut = new DockerService(_servers, _docker, _commands, _audit, _clock);
    }

    private static ContainerReport Report(char id, string name, string state, string? project = null, int restarts = 0)
        => new(new string(id, 64), name, "img:1", state, "Up", Now, 1, 1,
            new ContainerReportDetails(restarts, "always", project, project is null ? null : name, "8080->80/tcp", "lab_default", null, 2, 256L * 1024 * 1024));

    private async Task<(Guid ServerId, Guid AgentId, string Thumb)> SetupAsync(params ContainerReport[] reports)
    {
        var reg = await _serverService.RegisterAsync(new CreateServerRequest("APP-01", null, "10.8.0.11", null, Guid.NewGuid(), null, null, null), Admin, default);
        var en = await _serverService.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.2.0", "CSR"), "ip", default);
        var thumb = _servers.Servers.Single(s => s.Id == reg.Server.Id).Agent!.CertificateThumbprint!;
        await _sut.ReportInventoryAsync(en.AgentId, thumb, reports, default);
        return (reg.Server.Id, en.AgentId, thumb);
    }

    private Guid Id(string name) => _docker.Containers.Single(c => c.Name == name).Id;

    [Fact, Trait("Req", "RF041")]
    public async Task Container_dto_carries_inspect_details_and_restart_loop()
    {
        var (_, agentId, thumb) = await SetupAsync(Report('a', "api", "running", "fiado", restarts: 1));
        _clock.UtcNow = Now.AddMinutes(3);
        await _sut.ReportInventoryAsync(agentId, thumb, [Report('a', "api", "running", "fiado", restarts: 4)], default);

        var dto = Assert.Single(await _sut.ListContainersAsync(null, default));
        Assert.Equal("fiado", dto.ComposeProject);
        Assert.Equal("always", dto.RestartPolicy);
        Assert.Equal(2, dto.CpuLimit);
        Assert.Equal(256L * 1024 * 1024, dto.MemoryLimitBytes);
        Assert.Equal(3, dto.RestartsInWindow);
        Assert.True(dto.RestartLoop);
    }

    [Fact, Trait("Req", "RF038")]
    public async Task Logs_request_is_a_read_command_audited_without_content()
    {
        await SetupAsync(Report('a', "api", "running"));

        var op = await _sut.RequestLogsAsync(Id("api"), new ContainerLogsRequest(500, 30), Admin, default);

        var cmd = Assert.Single(_commands.Commands);
        Assert.Equal(AgentCommandType.ContainerLogs, cmd.CommandType);
        Assert.Contains("\"tail\":500", cmd.Payload);
        Assert.Contains("\"sinceMinutes\":30", cmd.Payload);
        Assert.Equal("ContainerLogs", op.OperationType);
        Assert.Contains(_audit.Entries, e => e.Action == "docker.container.logs" && e.Result == "Requested");
    }

    [Theory, Trait("Req", "RF038")]
    [InlineData(0, null)]
    [InlineData(2001, null)]
    [InlineData(100, 0)]
    [InlineData(100, 10081)]
    public async Task Logs_request_validates_limits(int tail, int? since)
    {
        await SetupAsync(Report('a', "api", "running"));
        await Assert.ThrowsAsync<DomainException>(() => _sut.RequestLogsAsync(Id("api"), new ContainerLogsRequest(tail, since), Admin, default));
    }

    [Fact, Trait("Req", "RF038")]
    public async Task Large_results_of_logs_are_kept()
    {
        var (_, agentId, thumb) = await SetupAsync(Report('a', "api", "running"));
        var op = await _sut.RequestLogsAsync(Id("api"), new ContainerLogsRequest(200, null), Admin, default);
        await _sut.PullCommandsAsync(agentId, thumb, 10, default);
        var text = new string('x', 50_000);

        await _sut.ReportCommandResultAsync(agentId, thumb, AgentCommandResult.Success(op.OperationId, text), default);

        Assert.Equal(50_000, (await _sut.GetOperationAsync(op.OperationId, default))!.Result!.Length);
        var audit = Assert.Single(_audit.Entries, e => e.Action == "docker.container.logs" && e.Result == "Success");
        Assert.DoesNotContain("xxxx", audit.Details);
    }

    [Fact, Trait("Req", "RF039")]
    public async Task Resources_request_goes_to_the_server_agent()
    {
        var (serverId, _, _) = await SetupAsync(Report('a', "api", "running"));

        var op = await _sut.RequestResourcesAsync(serverId, Admin, default);

        Assert.Equal("ListDockerResources", op.OperationType);
        Assert.Equal(AgentCommandType.ListDockerResources, Assert.Single(_commands.Commands).CommandType);
    }

    [Fact, Trait("Req", "RF044")]
    public async Task Settings_change_is_validated_and_audited_with_before_and_after()
    {
        await SetupAsync(Report('a', "api", "running"));

        var op = await _sut.RequestSettingsAsync(Id("api"), new ContainerSettingsRequest(1.5, 512, "unless-stopped"), Admin, default);

        var cmd = Assert.Single(_commands.Commands);
        Assert.Equal(AgentCommandType.UpdateContainer, cmd.CommandType);
        Assert.Contains("\"cpus\":1.5", cmd.Payload);
        Assert.Contains("\"memoryBytes\":536870912", cmd.Payload);
        Assert.Contains("\"restartPolicy\":\"unless-stopped\"", cmd.Payload);
        var audit = Assert.Single(_audit.Entries, e => e.Action == "docker.container.update");
        Assert.Contains("antes: cpus=2 memoria=256MB reinicio=always", audit.Details);
        Assert.Contains("depois: cpus=1.5 memoria=512MB reinicio=unless-stopped", audit.Details);
        Assert.Equal("UpdateContainer", op.OperationType);
        await Assert.ThrowsAsync<DomainException>(() => _sut.RequestSettingsAsync(Id("api"), new ContainerSettingsRequest(null, null, "talvez"), Admin, default));
    }

    [Fact, Trait("Req", "RF043")]
    public async Task Stacks_are_listed_and_stack_action_creates_one_command_per_eligible_container()
    {
        var (serverId, _, _) = await SetupAsync(Report('a', "fiado-api-1", "running", "fiado"), Report('b', "fiado-worker-1", "exited", "fiado"),
            Report('c', "avulso", "running"));

        var stack = Assert.Single(await _sut.ListStacksAsync(serverId, default));
        Assert.Equal("fiado", stack.Project);
        Assert.Equal("Partial", stack.State);
        Assert.Equal(2, stack.Containers.Count);

        var ops = await _sut.RequestStackActionAsync(serverId, "fiado", ContainerAction.Restart, Admin, default);

        Assert.Equal(2, ops.Count);
        Assert.All(_commands.Commands, c => Assert.Equal(AgentCommandType.RestartContainer, c.CommandType));
        Assert.Contains(_audit.Entries, e => e.Action == "docker.stack.restart" && e.Target.EndsWith("stack/fiado"));
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.RequestStackActionAsync(serverId, "nenhuma", ContainerAction.Stop, Admin, default));
    }

    [Fact, Trait("Req", "RF043")]
    public async Task Stack_action_with_nothing_eligible_is_a_conflict()
    {
        var (serverId, _, _) = await SetupAsync(Report('a', "fiado-api-1", "running", "fiado"));
        await Assert.ThrowsAsync<ConflictException>(() => _sut.RequestStackActionAsync(serverId, "fiado", ContainerAction.Start, Admin, default));
    }
}
