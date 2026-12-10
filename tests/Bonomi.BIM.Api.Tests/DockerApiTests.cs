using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Docker;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Contracts.Users;
using Grpc.Core;
using Microsoft.AspNetCore.SignalR.Client;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Fluxo completo do sprint 3 sobre a API real: inventário via mTLS, ação, execução pelo agente e tempo real.</summary>
[Trait("Req", "RF039")]
public sealed class DockerApiTests : IClassFixture<KestrelBimFactory>, IDisposable
{
    private readonly KestrelBimFactory _f;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bim-docker-{Guid.NewGuid()}");
    private static readonly string ApiId = new('a', 64);
    private static readonly string SqlId = new('b', 64);

    public DockerApiTests(KestrelBimFactory f)
    {
        _f = f;
        _f.StartServer();
    }

    private static ContainerReport Report(string id, string name, string state)
        => new(id, name, $"fiado/{name}:1.4.2", state, state == "running" ? "Up 3 hours" : "Exited (0) 1 hour ago", DateTimeOffset.UtcNow.AddHours(-3), 4.5, 300_000_000);

    private async Task<(Guid ServerId, GrpcAgentGatewayClient Gateway, ContainerDto Api)> AgentWithInventoryAsync(string name)
    {
        var (serverId, _, store) = await _f.EnrollMtlsAgentAsync(name, _dir);
        var gateway = new GrpcAgentGatewayClient(_f.GatewayUrl, store);
        Assert.Equal(2, await gateway.ReportInventoryAsync([Report(ApiId, "api", "running"), Report(SqlId, "sql", "exited")], default));
        var admin = await _f.RestClientAsync();
        var list = await admin.GetFromJsonAsync<List<ContainerDto>>($"api/v1/docker/containers?serverId={serverId}");
        return (serverId, gateway, list!.Single(c => c.Name == "api"));
    }

    private static HttpRequestMessage Action(Guid container, string action, string? key = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"api/v1/docker/containers/{container}/{action}");
        if (key is not null) req.Headers.Add("Idempotency-Key", key);
        return req;
    }

    [Fact, Trait("Req", "RF035")]
    public async Task Inventory_reported_over_mtls_is_listed()
    {
        var (serverId, gateway, api) = await AgentWithInventoryAsync("DOCKER-01");
        using var _ = gateway;

        Assert.Equal("Running", api.State);
        Assert.Equal("fiado/api:1.4.2", api.Image);
        Assert.Equal("DOCKER-01", api.ServerName);
        Assert.Equal(ApiId[..12], api.ShortId);

        var admin = await _f.RestClientAsync();
        var one = await admin.GetFromJsonAsync<ContainerDto>($"api/v1/docker/containers/{api.Id}");
        Assert.Equal(serverId, one!.ServerId);
        var summary = await admin.GetFromJsonAsync<DashboardSummaryDto>("api/v1/dashboard/summary");
        Assert.True(summary!.ContainersRunning >= 1);
        Assert.True(summary.ContainersStopped >= 1);
    }

    [Fact]
    public async Task Restart_end_to_end_is_executed_by_the_agent_and_audited()
    {
        var (serverId, gateway, api) = await AgentWithInventoryAsync("DOCKER-02");
        using var _ = gateway;
        var admin = await _f.RestClientAsync();

        var resp = await admin.SendAsync(Action(api.Id, "restart", "op-1"));
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        var accepted = (await resp.Content.ReadFromJsonAsync<OperationAcceptedDto>())!;
        Assert.Equal("Pending", accepted.Status);
        Assert.Equal("RestartContainer", accepted.OperationType);
        Assert.EndsWith($"/api/v1/docker/operations/{accepted.OperationId}", resp.Headers.Location!.ToString());

        var again = await (await admin.SendAsync(Action(api.Id, "restart", "op-1"))).Content.ReadFromJsonAsync<OperationAcceptedDto>();
        Assert.Equal(accepted.OperationId, again!.OperationId);

        var commands = await gateway.PullCommandsAsync(10, default);
        var command = Assert.Single(commands);
        Assert.Equal("RestartContainer", command.Type);
        Assert.Contains(ApiId, command.Payload);
        await gateway.ReportCommandResultAsync(AgentCommandResult.Success(command.Id, "reiniciado"), default);

        var op = await admin.GetFromJsonAsync<OperationDto>($"api/v1/docker/operations/{accepted.OperationId}");
        Assert.Equal("Succeeded", op!.Status);
        Assert.Equal(serverId, op.ServerId);
        var history = await admin.GetFromJsonAsync<List<OperationDto>>($"api/v1/docker/operations?serverId={serverId}");
        Assert.Single(history!);

        var audit = await admin.GetFromJsonAsync<AuditPage>("api/v1/audit?take=200");
        Assert.Contains(audit!.Items, a => a.Action == "docker.container.restart" && a.Result == "Requested" && a.Actor == BimApiFactory.AdminEmail);
        Assert.Contains(audit.Items, a => a.Action == "docker.container.restart" && a.Result == "Success");
        Assert.True(audit.ChainValid);
    }

    [Fact]
    public async Task Invalid_transition_returns_409_and_unknown_action_404()
    {
        var (_, gateway, api) = await AgentWithInventoryAsync("DOCKER-03");
        using var _ = gateway;
        var admin = await _f.RestClientAsync();

        Assert.Equal(HttpStatusCode.Conflict, (await admin.SendAsync(Action(api.Id, "start"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SendAsync(Action(api.Id, "delete"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SendAsync(Action(Guid.NewGuid(), "stop"))).StatusCode);
    }

    [Fact, Trait("Req", "RNF005")]
    public async Task Viewer_can_list_but_cannot_operate()
    {
        var (_, gateway, api) = await AgentWithInventoryAsync("DOCKER-04");
        using var _ = gateway;
        var admin = await _f.RestClientAsync();
        const string password = "Viewer!Senha-Forte1";
        (await admin.PostAsJsonAsync("api/v1/users", new CreateUserRequest("viewer-docker@bim.test", password, ["Viewer"]))).EnsureSuccessStatusCode();
        var viewer = await _f.RestClientAsync("viewer-docker@bim.test", password);

        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("api/v1/docker/containers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.SendAsync(Action(api.Id, "restart"))).StatusCode);
    }

    [Fact, Trait("Req", "RF038")]
    public async Task Logs_details_stacks_and_settings_over_the_api()
    {
        var (serverId, _, store) = await _f.EnrollMtlsAgentAsync("DOCKER-14", _dir);
        using var gateway = new GrpcAgentGatewayClient(_f.GatewayUrl, store);
        var details = new ContainerReportDetails(2, "always", "fiado", "api", "0.0.0.0:8080->80/tcp", "fiado_default", "volume:dados->/data", 1.5, 512L * 1024 * 1024);
        await gateway.ReportInventoryAsync([Report(ApiId, "fiado-api-1", "running") with { Details = details }], default);
        var admin = await _f.RestClientAsync();

        var api = (await admin.GetFromJsonAsync<List<ContainerDto>>($"api/v1/docker/containers?serverId={serverId}"))!.Single();
        Assert.Equal("fiado", api.ComposeProject);
        Assert.Equal(1.5, api.CpuLimit);
        Assert.Equal("0.0.0.0:8080->80/tcp", api.Ports);

        var stacks = await admin.GetFromJsonAsync<List<DockerStackDto>>($"api/v1/docker/stacks?serverId={serverId}");
        Assert.Equal("fiado", Assert.Single(stacks!).Project);

        var logs = await admin.PostAsJsonAsync($"api/v1/docker/containers/{api.Id}/logs", new ContainerLogsRequest(100, 15));
        Assert.Equal(HttpStatusCode.Accepted, logs.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"api/v1/docker/containers/{api.Id}/logs", new ContainerLogsRequest(5000, null))).StatusCode);

        var settings = await admin.PutAsJsonAsync($"api/v1/docker/containers/{api.Id}/settings", new ContainerSettingsRequest(2, 1024, "unless-stopped"));
        Assert.Equal(HttpStatusCode.Accepted, settings.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"api/v1/docker/servers/{serverId}/resources", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"api/v1/docker/stacks/{serverId}/fiado/restart", null)).StatusCode);

        var types = (await gateway.PullCommandsAsync(10, default)).Select(c => c.Type).ToList();
        Assert.Equal(["ContainerLogs", "UpdateContainer", "ListDockerResources", "RestartContainer"], types);
    }

    [Fact, Trait("Req", "RNF005")]
    public async Task Logs_need_docker_logs_permission()
    {
        var (_, gateway, api) = await AgentWithInventoryAsync("DOCKER-15");
        using var _ = gateway;
        var admin = await _f.RestClientAsync();
        const string password = "Viewer!Senha-Forte1";
        (await admin.PostAsJsonAsync("api/v1/users", new CreateUserRequest("viewer-logs@bim.test", password, ["Viewer"]))).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("api/v1/users", new CreateUserRequest("operator-logs@bim.test", password, ["Operator"]))).EnsureSuccessStatusCode();
        var viewer = await _f.RestClientAsync("viewer-logs@bim.test", password);
        var op = await _f.RestClientAsync("operator-logs@bim.test", password);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"api/v1/docker/containers/{api.Id}/logs", new ContainerLogsRequest())).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await op.PostAsJsonAsync($"api/v1/docker/containers/{api.Id}/logs", new ContainerLogsRequest())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PutAsJsonAsync($"api/v1/docker/containers/{api.Id}/settings", new ContainerSettingsRequest(1, null, null))).StatusCode);
    }

    [Fact]
    public async Task Anonymous_cannot_list_containers()
    {
        using var http = new HttpClient { BaseAddress = new Uri(_f.RestUrl) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/v1/docker/containers")).StatusCode);
    }

    [Fact, Trait("Req", "RF033")]
    public async Task Agent_cannot_report_result_for_another_agents_command()
    {
        var (_, gateway, api) = await AgentWithInventoryAsync("DOCKER-05");
        using var _ = gateway;
        var (_, _, otherStore) = await _f.EnrollMtlsAgentAsync("DOCKER-06", _dir);
        using var other = new GrpcAgentGatewayClient(_f.GatewayUrl, otherStore);
        var admin = await _f.RestClientAsync();
        var accepted = await (await admin.SendAsync(Action(api.Id, "stop"))).Content.ReadFromJsonAsync<OperationAcceptedDto>();

        Assert.Empty(await other.PullCommandsAsync(10, default));
        var ex = await Assert.ThrowsAsync<RpcException>(() => other.ReportCommandResultAsync(AgentCommandResult.Success(accepted!.OperationId, "x"), default));
        Assert.Equal(StatusCode.PermissionDenied, ex.StatusCode);
    }

    [Fact, Trait("Req", "RF010")]
    public async Task Dashboard_hub_pushes_server_and_operation_changes()
    {
        var (serverId, gateway, api) = await AgentWithInventoryAsync("DOCKER-07");
        using var _ = gateway;
        var token = await _f.LoginTokenAsync();
        await using var hub = new HubConnectionBuilder()
            .WithUrl($"{_f.RestUrl}hubs/dashboard", o => o.AccessTokenProvider = () => Task.FromResult<string?>(token))
            .Build();
        var serverChanged = new TaskCompletionSource<ServerDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operationChanged = new TaskCompletionSource<OperationDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var containersChanged = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<ServerDto>("serverChanged", s => { if (s.Id == serverId) serverChanged.TrySetResult(s); });
        hub.On<OperationDto>("operationChanged", o => { if (o.ServerId == serverId) operationChanged.TrySetResult(o); });
        hub.On<Guid>("containersChanged", id => { if (id == serverId) containersChanged.TrySetResult(id); });
        await hub.StartAsync();

        await gateway.SendAsync(new HeartbeatRequest("Ubuntu", 2, 8_000, 80_000, "1.1.0", new MetricsPayload(21, 30, 40, 0, 0)), default);
        await gateway.ReportInventoryAsync([Report(ApiId, "api", "running")], default);
        var admin = await _f.RestClientAsync();
        await admin.SendAsync(Action(api.Id, "restart"));

        var timeout = TimeSpan.FromSeconds(10);
        Assert.Equal("Online", (await serverChanged.Task.WaitAsync(timeout)).Status);
        Assert.Equal(serverId, await containersChanged.Task.WaitAsync(timeout));
        Assert.Equal("Pending", (await operationChanged.Task.WaitAsync(timeout)).Status);
    }

    [Fact, Trait("Req", "RF010")]
    public async Task Dashboard_hub_requires_authentication()
    {
        await using var hub = new HubConnectionBuilder().WithUrl($"{_f.RestUrl}hubs/dashboard").Build();
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => hub.StartAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }
}
