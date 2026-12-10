using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Docker;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Docker;

namespace Bonomi.BIM.UnitTests.Application;

[Trait("Req", "RF039")]
public class DockerServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly Actor Admin = new("devops@bonomi", "10.0.0.9");
    private static readonly string ApiId = new('a', 64);
    private static readonly string SqlId = new('b', 64);

    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _servers = new();
    private readonly InMemoryDockerRepository _docker = new();
    private readonly InMemoryAgentCommandRepository _commands = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly ServerService _serverService;
    private readonly DockerService _sut;

    public DockerServiceTests()
    {
        _serverService = new ServerService(_servers, _audit, _clock, new FakeCertificateAuthority(), _commands, _notifier);
        _sut = new DockerService(_servers, _docker, _commands, _audit, _clock, _notifier);
    }

    private async Task<(Guid ServerId, Guid AgentId, string Thumbprint)> EnrolledAgentAsync(string name = "APP-01")
    {
        var reg = await _serverService.RegisterAsync(new CreateServerRequest(name, null, "10.8.0.11", null, Guid.NewGuid(), null, null, null), Admin, default);
        var en = await _serverService.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.2.0", "CSR"), "ip", default);
        var thumb = _servers.Servers.Single(s => s.Id == reg.Server.Id).Agent!.CertificateThumbprint!;
        return (reg.Server.Id, en.AgentId, thumb);
    }

    private static ContainerReport Report(string id, string name, string state)
        => new(id, name, "fiado/" + name + ":1.0", state, state == "running" ? "Up 5 minutes" : "Exited (0)", Now.AddMinutes(-5), 3.2, 128_000_000);

    private async Task<(Guid ServerId, Guid AgentId, string Thumb, Guid ApiContainer)> WithInventoryAsync(string apiState = "running")
    {
        var (serverId, agentId, thumb) = await EnrolledAgentAsync();
        await _sut.ReportInventoryAsync(agentId, thumb, [Report(ApiId, "api", apiState), Report(SqlId, "sql", "exited")], default);
        return (serverId, agentId, thumb, _docker.Containers.Single(c => c.Name == "api").Id);
    }

    [Fact, Trait("Req", "RF035")]
    public async Task Inventory_report_is_stored_and_listed_with_server_name()
    {
        var (serverId, _, _, _) = await WithInventoryAsync();

        var list = await _sut.ListContainersAsync(serverId, default);

        Assert.Equal(["api", "sql"], list.Select(c => c.Name));
        var api = list[0];
        Assert.Equal("APP-01", api.ServerName);
        Assert.Equal("Running", api.State);
        Assert.Equal("fiado/api:1.0", api.Image);
        Assert.Equal(ApiId[..12], api.ShortId);
        Assert.Equal(3.2, api.CpuPercent);
        Assert.Contains($"containers:{serverId}", _notifier.Events);
    }

    [Fact, Trait("Req", "RF003")]
    public async Task Counts_running_and_stopped_containers()
    {
        await WithInventoryAsync();
        Assert.Equal((1, 1), await _sut.CountContainersAsync(default));
    }

    [Fact, Trait("Req", "CT022")]
    public async Task Inventory_from_unknown_certificate_is_rejected()
    {
        var (_, agentId, _) = await EnrolledAgentAsync();
        await Assert.ThrowsAsync<UnauthorizedAgentException>(() => _sut.ReportInventoryAsync(agentId, "OUTRO", [Report(ApiId, "api", "running")], default));
        Assert.Empty(_docker.Containers);
    }

    [Fact]
    public async Task Restart_request_creates_pending_command_audits_and_notifies()
    {
        var (_, agentId, _, container) = await WithInventoryAsync();

        var op = await _sut.RequestActionAsync(container, ContainerAction.Restart, "key-1", Admin, default);

        Assert.Equal("Pending", op.Status);
        Assert.Equal("RestartContainer", op.OperationType);
        var cmd = Assert.Single(_commands.Commands);
        Assert.Equal(op.OperationId, cmd.Id);
        Assert.Equal(agentId, cmd.AgentId);
        Assert.Equal(AgentCommandType.RestartContainer, cmd.CommandType);
        Assert.Contains(ApiId, cmd.Payload);
        Assert.Equal(Now.AddMinutes(5), cmd.ExpiresAt);
        Assert.Equal("devops@bonomi", cmd.RequestedByName);
        var entry = Assert.Single(_audit.Entries, e => e.Action == "docker.container.restart");
        Assert.Equal("Requested", entry.Result);
        Assert.Equal("devops@bonomi", entry.Actor);
        Assert.Contains("operation:Pending", _notifier.Events);
    }

    [Fact, Trait("Req", "CT021")]
    public async Task Same_idempotency_key_returns_same_operation()
    {
        var (_, _, _, container) = await WithInventoryAsync();

        var first = await _sut.RequestActionAsync(container, ContainerAction.Restart, "key-1", Admin, default);
        var second = await _sut.RequestActionAsync(container, ContainerAction.Restart, "key-1", Admin, default);

        Assert.Equal(first.OperationId, second.OperationId);
        Assert.Single(_commands.Commands);
    }

    [Fact]
    public async Task Missing_idempotency_key_generates_a_new_one_each_time()
    {
        var (_, _, _, container) = await WithInventoryAsync();
        await _sut.RequestActionAsync(container, ContainerAction.Restart, null, Admin, default);
        await _sut.RequestActionAsync(container, ContainerAction.Restart, " ", Admin, default);
        Assert.Equal(2, _commands.Commands.Count);
    }

    [Fact]
    public async Task Remove_only_for_stopped_containers_and_audited()
    {
        var (_, _, _, running) = await WithInventoryAsync();
        await Assert.ThrowsAsync<ConflictException>(() => _sut.RequestActionAsync(running, ContainerAction.Remove, null, Admin, default));

        var stopped = _docker.Containers.Single(c => c.Name == "sql").Id;
        var op = await _sut.RequestActionAsync(stopped, ContainerAction.Remove, null, Admin, default);
        Assert.Equal("RemoveContainer", op.OperationType);
        Assert.Equal(AgentCommandType.RemoveContainer, Assert.Single(_commands.Commands).CommandType);
        Assert.Contains(_audit.Entries, e => e.Action == "docker.container.remove");
    }

    [Fact]
    public async Task Start_on_running_container_is_a_conflict()
    {
        var (_, _, _, container) = await WithInventoryAsync();
        await Assert.ThrowsAsync<ConflictException>(() => _sut.RequestActionAsync(container, ContainerAction.Start, null, Admin, default));
        Assert.Empty(_commands.Commands);
    }

    [Fact]
    public async Task Unknown_container_is_not_found()
        => await Assert.ThrowsAsync<NotFoundException>(() => _sut.RequestActionAsync(Guid.NewGuid(), ContainerAction.Stop, null, Admin, default));

    [Fact, Trait("Req", "RF033")]
    public async Task Revoked_agent_does_not_receive_commands()
    {
        var (_, agentId, _, container) = await WithInventoryAsync();
        await _serverService.RevokeAgentAsync(agentId, "comprometido", Admin, default);

        await Assert.ThrowsAsync<ConflictException>(() => _sut.RequestActionAsync(container, ContainerAction.Stop, null, Admin, default));
    }

    [Fact]
    public async Task Pull_marks_commands_dispatched_and_heartbeat_reports_pending_count()
    {
        var (_, agentId, thumb, container) = await WithInventoryAsync();
        await _sut.RequestActionAsync(container, ContainerAction.Stop, "k", Admin, default);

        var hb = await _serverService.RecordHeartbeatByCertificateAsync(agentId, thumb, HeartbeatRequest.Empty, default);
        Assert.Equal(1, hb.PendingCommands);

        var pulled = await _sut.PullCommandsAsync(agentId, thumb, 10, default);

        var envelope = Assert.Single(pulled);
        Assert.Equal("StopContainer", envelope.Type);
        Assert.Equal("k", envelope.IdempotencyKey);
        Assert.Equal(AgentCommandStatus.Dispatched, _commands.Commands.Single().Status);
        Assert.Empty(await _sut.PullCommandsAsync(agentId, thumb, 10, default));
        Assert.Equal(0, (await _serverService.RecordHeartbeatByCertificateAsync(agentId, thumb, HeartbeatRequest.Empty, default)).PendingCommands);
    }

    [Fact]
    public async Task Expired_command_is_not_delivered()
    {
        var (_, agentId, thumb, container) = await WithInventoryAsync();
        await _sut.RequestActionAsync(container, ContainerAction.Stop, "k", Admin, default);
        _clock.UtcNow = Now.AddMinutes(6);

        Assert.Empty(await _sut.PullCommandsAsync(agentId, thumb, 10, default));
        Assert.Equal(AgentCommandStatus.Expired, _commands.Commands.Single().Status);
    }

    [Fact]
    public async Task Success_result_completes_command_and_is_audited_for_the_agent()
    {
        var (_, agentId, thumb, container) = await WithInventoryAsync();
        var op = await _sut.RequestActionAsync(container, ContainerAction.Restart, "k", Admin, default);
        await _sut.PullCommandsAsync(agentId, thumb, 10, default);

        await _sut.ReportCommandResultAsync(agentId, thumb, AgentCommandResult.Success(op.OperationId, "reiniciado"), default);

        var result = await _sut.GetOperationAsync(op.OperationId, default);
        Assert.Equal("Succeeded", result!.Status);
        Assert.Equal("devops@bonomi", result.RequestedBy);
        Assert.Equal("container/api", result.Target);
        Assert.Contains(_audit.Entries, e => e.Action == "docker.container.restart" && e.Result == "Success" && e.Actor == $"agent/{agentId}");
        Assert.Contains("operation:Succeeded", _notifier.Events);
    }

    [Fact]
    public async Task Failure_result_is_recorded_with_error()
    {
        var (_, agentId, thumb, container) = await WithInventoryAsync();
        var op = await _sut.RequestActionAsync(container, ContainerAction.Restart, "k", Admin, default);
        await _sut.PullCommandsAsync(agentId, thumb, 10, default);

        await _sut.ReportCommandResultAsync(agentId, thumb, AgentCommandResult.Failure(op.OperationId, "operações Docker desabilitadas"), default);

        var result = await _sut.GetOperationAsync(op.OperationId, default);
        Assert.Equal("Failed", result!.Status);
        Assert.Equal("operações Docker desabilitadas", result.Error);
        Assert.Contains(_audit.Entries, e => e.Action == "docker.container.restart" && e.Result == "Failed");
    }

    [Fact, Trait("Req", "RF033")]
    public async Task Agent_cannot_report_result_of_another_agents_command()
    {
        var (_, agentId, thumb, container) = await WithInventoryAsync();
        var op = await _sut.RequestActionAsync(container, ContainerAction.Restart, "k", Admin, default);
        await _sut.PullCommandsAsync(agentId, thumb, 10, default);
        var (_, otherAgent, otherThumb) = await EnrolledAgentAsync("APP-02");

        await Assert.ThrowsAsync<UnauthorizedAgentException>(() =>
            _sut.ReportCommandResultAsync(otherAgent, otherThumb, AgentCommandResult.Success(op.OperationId, "x"), default));
        Assert.Equal(AgentCommandStatus.Dispatched, _commands.Commands.Single().Status);
    }

    [Fact]
    public async Task Repeated_result_is_ignored()
    {
        var (_, agentId, thumb, container) = await WithInventoryAsync();
        var op = await _sut.RequestActionAsync(container, ContainerAction.Restart, "k", Admin, default);
        await _sut.PullCommandsAsync(agentId, thumb, 10, default);
        await _sut.ReportCommandResultAsync(agentId, thumb, AgentCommandResult.Success(op.OperationId, "ok"), default);

        await _sut.ReportCommandResultAsync(agentId, thumb, AgentCommandResult.Failure(op.OperationId, "tarde"), default);

        Assert.Equal(AgentCommandStatus.Succeeded, _commands.Commands.Single().Status);
        Assert.Single(_audit.Entries, e => e.Action == "docker.container.restart" && e.Result != "Requested");
    }

    [Fact, Trait("Req", "RF034")]
    public async Task Operation_history_is_listed_by_server_newest_first()
    {
        var (serverId, agentId, thumb, container) = await WithInventoryAsync();
        await _sut.RequestActionAsync(container, ContainerAction.Stop, "k1", Admin, default);
        _clock.UtcNow = Now.AddSeconds(1);
        await _sut.RequestActionAsync(container, ContainerAction.Restart, "k2", Admin, default);

        var history = await _sut.ListOperationsAsync(serverId, 50, default);

        Assert.Equal(["RestartContainer", "StopContainer"], history.Select(h => h.OperationType));
        Assert.All(history, h => Assert.Equal(serverId, h.ServerId));
    }

    [Fact, Trait("Req", "RF010")]
    public async Task Heartbeat_notifies_server_change()
    {
        var (serverId, agentId, thumb) = await EnrolledAgentAsync();
        _notifier.Events.Clear();
        await _serverService.RecordHeartbeatByCertificateAsync(agentId, thumb, HeartbeatRequest.Empty, default);
        Assert.Contains($"server:{serverId}", _notifier.Events);
    }
}
