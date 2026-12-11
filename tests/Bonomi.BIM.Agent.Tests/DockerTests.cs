using System.Net;
using System.Text;
using System.Text.Json;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Agent.Docker;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Tests;

/// <summary>HttpMessageHandler de teste: responde por rota e registra as chamadas.</summary>
internal sealed class FakeDockerHandler : HttpMessageHandler
{
    public List<string> Calls { get; } = new();
    public Dictionary<string, (HttpStatusCode Status, string Body)> Routes { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var key = $"{request.Method} {request.RequestUri!.PathAndQuery}";
        Calls.Add(key);
        var (status, body) = Routes.TryGetValue(key, out var r) ? r : (HttpStatusCode.NotFound, "{\"message\":\"no such container\"}");
        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}

[Trait("Req", "RF035")]
public class DockerEngineClientTests
{
    private static readonly string Id = new('a', 64);

    private const string ListJson = """
    [
      {"Id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","Names":["/fiado-api"],"Image":"fiado/api:1.4.2",
       "State":"running","Status":"Up 3 hours","Created":1765281600},
      {"Id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","Names":["/sql"],"Image":"mcr.microsoft.com/mssql/server:2022-latest",
       "State":"exited","Status":"Exited (0) 2 hours ago","Created":1765281000}
    ]
    """;

    private const string StatsJson = """
    {"cpu_stats":{"cpu_usage":{"total_usage":400000000},"system_cpu_usage":20000000000,"online_cpus":4},
     "precpu_stats":{"cpu_usage":{"total_usage":200000000},"system_cpu_usage":18000000000},
     "memory_stats":{"usage":314572800,"stats":{"inactive_file":10485760}}}
    """;

    private static (DockerEngineClient Client, FakeDockerHandler Handler) Create()
    {
        var h = new FakeDockerHandler();
        h.Routes["GET /containers/json?all=true"] = (HttpStatusCode.OK, ListJson);
        h.Routes[$"GET /containers/{Id}/stats?stream=false"] = (HttpStatusCode.OK, StatsJson);
        return (new DockerEngineClient(new HttpClient(h) { BaseAddress = new Uri("http://docker/") }), h);
    }

    [Fact]
    public async Task Lists_all_containers_with_stats_only_for_running_ones()
    {
        var (client, handler) = Create();

        var list = await client.ListContainersAsync(default);

        Assert.Equal(2, list.Count);
        var api = list[0];
        Assert.Equal(Id, api.ContainerId);
        Assert.Equal("fiado-api", api.Name);
        Assert.Equal("fiado/api:1.4.2", api.Image);
        Assert.Equal("running", api.State);
        Assert.Equal("Up 3 hours", api.Status);
        Assert.Equal(40.0, api.CpuPercent!.Value, 3);
        Assert.Equal(304087040, api.MemoryBytes);
        Assert.Null(list[1].CpuPercent);
        Assert.DoesNotContain(handler.Calls, c => c.Contains(new string('b', 64) + "/stats"));
    }

    [Fact]
    public async Task Stats_failure_does_not_break_inventory()
    {
        var (client, handler) = Create();
        handler.Routes.Remove($"GET /containers/{Id}/stats?stream=false");

        var list = await client.ListContainersAsync(default);

        Assert.Equal(2, list.Count);
        Assert.Null(list[0].CpuPercent);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    [InlineData("restart")]
    public async Task Actions_post_to_the_engine(string action)
    {
        var (client, handler) = Create();
        handler.Routes[$"POST /containers/{Id}/{action}"] = (HttpStatusCode.NoContent, "");

        var changed = await client.ExecuteAsync(action, Id, default);

        Assert.True(changed);
        Assert.Contains($"POST /containers/{Id}/{action}", handler.Calls);
    }

    [Fact]
    public async Task Remove_deletes_without_force()
    {
        var (client, handler) = Create();
        handler.Routes[$"DELETE /containers/{Id}"] = (HttpStatusCode.NoContent, "");
        Assert.True(await client.ExecuteAsync("remove", Id, default));
        Assert.Equal([$"DELETE /containers/{Id}"], handler.Calls); // sem ?force=true: container rodando é recusado pelo Docker
    }

    [Fact]
    public async Task Not_modified_means_already_in_desired_state()
    {
        var (client, handler) = Create();
        handler.Routes[$"POST /containers/{Id}/start"] = (HttpStatusCode.NotModified, "");
        Assert.False(await client.ExecuteAsync("start", Id, default));
    }

    [Fact]
    public async Task Engine_error_is_raised_with_message()
    {
        var (client, _) = Create();
        var ex = await Assert.ThrowsAsync<DockerEngineException>(() => client.ExecuteAsync("stop", Id, default));
        Assert.Contains("no such container", ex.Message);
    }

    [Theory]
    [InlineData("../../images/create")]
    [InlineData("abc")]
    [InlineData("aaaaaaaaaaaa?x=1")]
    public async Task Invalid_container_id_never_reaches_the_engine(string id)
    {
        var (client, handler) = Create();
        await Assert.ThrowsAsync<ArgumentException>(() => client.ExecuteAsync("stop", id, default));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Unknown_action_is_rejected()
    {
        var (client, handler) = Create();
        await Assert.ThrowsAsync<ArgumentException>(() => client.ExecuteAsync("kill", Id, default));
        Assert.Empty(handler.Calls);
    }
}

[Trait("Req", "RF039")]
public class ContainerCommandHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Id = new('c', 64);

    private sealed class FakeEngine : IDockerEngine
    {
        public List<(string Action, string Id)> Executed { get; } = new();
        public Exception? Throw { get; set; }
        public Task<IReadOnlyList<ContainerReport>> ListContainersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ContainerReport>>([]);
        public Task<bool> ExecuteAsync(string action, string containerId, CancellationToken ct)
        {
            if (Throw is not null) throw Throw;
            Executed.Add((action, containerId));
            return Task.FromResult(true);
        }
    }

    private static AgentCommandEnvelope Cmd(string type, string payload)
        => new(Guid.NewGuid(), type, payload, Guid.NewGuid().ToString(), Now.AddMinutes(5));

    [Theory]
    [InlineData("StartContainer", "start")]
    [InlineData("StopContainer", "stop")]
    [InlineData("RestartContainer", "restart")]
    public async Task Executes_the_matching_engine_action(string type, string action)
    {
        var engine = new FakeEngine();
        var dispatcher = new CommandDispatcher(ContainerCommandHandler.All(engine, allowOperations: true), () => Now);

        var r = await dispatcher.DispatchAsync(Cmd(type, JsonSerializer.Serialize(new { containerId = Id })), default);

        Assert.True(r.Succeeded, r.Error);
        Assert.Equal((action, Id), Assert.Single(engine.Executed));
    }

    [Fact, Trait("Req", "RNF023")]
    public async Task Operations_disabled_by_default_fail_without_touching_docker()
    {
        var engine = new FakeEngine();
        var dispatcher = new CommandDispatcher(ContainerCommandHandler.All(engine, allowOperations: false), () => Now);

        var r = await dispatcher.DispatchAsync(Cmd("RestartContainer", JsonSerializer.Serialize(new { containerId = Id })), default);

        Assert.False(r.Succeeded);
        Assert.Contains("desabilitadas", r.Error);
        Assert.Empty(engine.Executed);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("não é json")]
    [InlineData("{\"containerId\":\"../x\"}")]
    public async Task Bad_payload_fails(string payload)
    {
        var engine = new FakeEngine();
        var dispatcher = new CommandDispatcher(ContainerCommandHandler.All(engine, allowOperations: true), () => Now);

        var r = await dispatcher.DispatchAsync(Cmd("StopContainer", payload), default);

        Assert.False(r.Succeeded);
        Assert.Empty(engine.Executed);
    }

    [Fact]
    public async Task Engine_error_becomes_failed_result()
    {
        var engine = new FakeEngine { Throw = new DockerEngineException("no such container") };
        var dispatcher = new CommandDispatcher(ContainerCommandHandler.All(engine, allowOperations: true), () => Now);

        var r = await dispatcher.DispatchAsync(Cmd("StopContainer", JsonSerializer.Serialize(new { containerId = Id })), default);

        Assert.False(r.Succeeded);
        Assert.Contains("no such container", r.Error);
    }
}

[Trait("Req", "RF039")]
public class AgentCycleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeGateway : IAgentGateway
    {
        public Queue<AgentCommandEnvelope> Pending { get; } = new();
        public List<AgentCommandResult> Results { get; } = new();
        public int InventoryReports { get; private set; }
        public int Pulls { get; private set; }

        public Task<int> ReportInventoryAsync(IReadOnlyList<ContainerReport> containers, CancellationToken ct) { InventoryReports++; return Task.FromResult(containers.Count); }
        public Task<IReadOnlyList<AgentCommandEnvelope>> PullCommandsAsync(int max, CancellationToken ct)
        {
            Pulls++;
            var list = new List<AgentCommandEnvelope>();
            while (Pending.Count > 0 && list.Count < max) list.Add(Pending.Dequeue());
            return Task.FromResult<IReadOnlyList<AgentCommandEnvelope>>(list);
        }
        public Task ReportCommandResultAsync(AgentCommandResult result, CancellationToken ct) { Results.Add(result); return Task.CompletedTask; }
    }

    private sealed class StaticEngine : IDockerEngine
    {
        public Task<IReadOnlyList<ContainerReport>> ListContainersAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ContainerReport>>([new(new string('a', 64), "api", "img", "running", "Up", null, null, null)]);
        public Task<bool> ExecuteAsync(string action, string containerId, CancellationToken ct) => Task.FromResult(true);
    }

    /// <summary>Docker Desktop sem sessão no Windows: o pipe não responde nunca, ou dá timeout (produção 11/12).</summary>
    private sealed class BrokenEngine(bool hang) : IDockerEngine
    {
        public int Calls;
        public Task<IReadOnlyList<ContainerReport>> ListContainersAsync(CancellationToken ct)
        {
            Calls++;
            return hang ? new TaskCompletionSource<IReadOnlyList<ContainerReport>>().Task // ignora o token, como um pipe travado
                : Task.FromException<IReadOnlyList<ContainerReport>>(new HttpRequestException("The operation has timed out. (docker:80)"));
        }
        public Task<bool> ExecuteAsync(string action, string containerId, CancellationToken ct) => Task.FromResult(true);
    }

    private AgentCycle BrokenLoop(BrokenEngine engine, List<string> log)
        => new(engine, new CommandDispatcher(ContainerCommandHandler.All(engine, false), () => _now), () => _now, TimeSpan.FromSeconds(15),
            dockerTimeout: TimeSpan.FromMilliseconds(200), dockerBackoff: TimeSpan.FromMinutes(5), log: log.Add);

    [Fact] // SDD §33, D67
    public async Task Docker_that_never_answers_does_not_freeze_the_cycle()
    {
        var engine = new BrokenEngine(hang: true);
        var log = new List<string>();
        var loop = BrokenLoop(engine, log);

        var run = loop.RunOnceAsync(_gateway, pendingCommands: 0, default);
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5))));
        await run; // não lança
        Assert.Equal(0, _gateway.InventoryReports);
        Assert.Contains(log, l => l.Contains("Docker"));
    }

    [Fact] // SDD §33, D67
    public async Task Docker_error_is_logged_once_and_retried_only_after_the_backoff()
    {
        var engine = new BrokenEngine(hang: false);
        var log = new List<string>();
        var loop = BrokenLoop(engine, log);

        await loop.RunOnceAsync(_gateway, pendingCommands: 0, default);
        _now = T0.AddSeconds(30);
        await loop.RunOnceAsync(_gateway, pendingCommands: 0, default);
        Assert.Equal(1, engine.Calls);
        Assert.Single(log);
        Assert.Contains("docker:80", log[0]);

        _now = T0.AddMinutes(6);
        await loop.RunOnceAsync(_gateway, pendingCommands: 0, default);
        Assert.Equal(2, engine.Calls);
        Assert.Single(log); // mesmo erro: não repete no log
    }

    private DateTimeOffset _now = T0;
    private readonly FakeGateway _gateway = new();

    private AgentCycle Loop(bool allow = true)
    {
        var engine = new StaticEngine();
        return new AgentCycle(engine, new CommandDispatcher(ContainerCommandHandler.All(engine, allow), () => _now), () => _now, TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task First_cycle_reports_inventory_then_waits_for_the_interval()
    {
        var loop = Loop();

        await loop.RunOnceAsync(_gateway, pendingCommands: 0, default);
        await loop.RunOnceAsync(_gateway, pendingCommands: 0, default);
        Assert.Equal(1, _gateway.InventoryReports);

        _now = T0.AddSeconds(16);
        await loop.RunOnceAsync(_gateway, pendingCommands: 0, default);
        Assert.Equal(2, _gateway.InventoryReports);
    }

    [Fact]
    public async Task Pulls_only_when_heartbeat_says_there_are_commands()
    {
        var loop = Loop();
        await loop.RunOnceAsync(_gateway, pendingCommands: 0, default);
        Assert.Equal(0, _gateway.Pulls);
    }

    [Fact]
    public async Task Executes_pending_commands_reports_results_and_refreshes_inventory()
    {
        var loop = Loop();
        await loop.RunOnceAsync(_gateway, 0, default);
        var cmd = new AgentCommandEnvelope(Guid.NewGuid(), "RestartContainer", JsonSerializer.Serialize(new { containerId = new string('a', 64) }), "k", T0.AddMinutes(5));
        _gateway.Pending.Enqueue(cmd);

        await loop.RunOnceAsync(_gateway, pendingCommands: 1, default);

        var result = Assert.Single(_gateway.Results);
        Assert.Equal(cmd.Id, result.CommandId);
        Assert.True(result.Succeeded);
        Assert.Equal(2, _gateway.InventoryReports); // atualizado logo após a ação, sem esperar o intervalo
    }

    [Fact, Trait("Req", "CT021")]
    public async Task Same_command_delivered_twice_runs_once_but_is_answered_twice()
    {
        var loop = Loop();
        var cmd = new AgentCommandEnvelope(Guid.NewGuid(), "StopContainer", JsonSerializer.Serialize(new { containerId = new string('a', 64) }), "k", T0.AddMinutes(5));
        _gateway.Pending.Enqueue(cmd);
        _gateway.Pending.Enqueue(cmd);

        await loop.RunOnceAsync(_gateway, 2, default);

        Assert.Equal(2, _gateway.Results.Count);
        Assert.All(_gateway.Results, r => Assert.True(r.Succeeded));
    }
}

public class DockerSocketTransportTests
{
    [Fact]
    public async Task Http_client_talks_to_the_engine_over_a_unix_socket()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), $"bim-docker-{Guid.NewGuid():N}.sock");
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        var server = Task.Run(async () =>
        {
            using var conn = await listener.AcceptAsync();
            var buffer = new byte[4096];
            var request = Encoding.ASCII.GetString(buffer, 0, await conn.ReceiveAsync(buffer));
            const string body = "[]";
            await conn.SendAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            return request;
        });

        try
        {
            var client = new DockerEngineClient(DockerEngineClient.CreateHttpClient($"unix://{path}"));
            Assert.Empty(await client.ListContainersAsync(default));
            Assert.StartsWith("GET /containers/json?all=true HTTP/1.1", await server);
        }
        finally { File.Delete(path); }
    }
}
