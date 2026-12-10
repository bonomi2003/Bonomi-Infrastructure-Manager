using System.Net;
using System.Text;
using System.Text.Json;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Agent.Docker;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Tests;

/// <summary>Sprint 14 (SDD §24): inspect, logs, volumes/redes e edição no agente.</summary>
[Trait("Module", "MOD-04")]
public class DockerOperationsTests
{
    private static readonly string Id = new('a', 64);
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private const string InspectJson = """
    {"Id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","RestartCount":4,
     "Config":{"Tty":false,"Labels":{"com.docker.compose.project":"fiado","com.docker.compose.service":"api"}},
     "HostConfig":{"RestartPolicy":{"Name":"on-failure","MaximumRetryCount":5},"NanoCpus":1500000000,"Memory":536870912},
     "NetworkSettings":{"Ports":{"80/tcp":[{"HostIp":"0.0.0.0","HostPort":"8080"}],"443/tcp":null},"Networks":{"fiado_default":{},"bridge":{}}},
     "Mounts":[{"Type":"volume","Name":"dados","Source":"/var/lib/docker/volumes/dados/_data","Destination":"/data"},
               {"Type":"bind","Source":"/srv/conf","Destination":"/etc/app"}]}
    """;

    private static (DockerEngineClient Client, FakeDockerHandler Handler) Create()
    {
        var h = new FakeDockerHandler();
        h.Routes["GET /containers/json?all=true"] = (HttpStatusCode.OK,
            "[{\"Id\":\"" + Id + "\",\"Names\":[\"/fiado-api-1\"],\"Image\":\"fiado/api:1\",\"State\":\"exited\",\"Status\":\"Exited (1)\"}]");
        h.Routes[$"GET /containers/{Id}/json"] = (HttpStatusCode.OK, InspectJson);
        return (new DockerEngineClient(new HttpClient(h) { BaseAddress = new Uri("http://docker/") }), h);
    }

    [Fact, Trait("Req", "RF041")]
    public void Inspect_becomes_inventory_details()
    {
        var d = DockerEngineClient.ParseDetails(JsonDocument.Parse(InspectJson).RootElement);

        Assert.Equal(4, d.RestartCount);
        Assert.Equal("on-failure:5", d.RestartPolicy);
        Assert.Equal("fiado", d.ComposeProject);
        Assert.Equal("api", d.ComposeService);
        Assert.Equal("0.0.0.0:8080->80/tcp, 443/tcp", d.Ports);
        Assert.Equal("bridge, fiado_default", d.Networks);
        Assert.Equal("volume:dados->/data, bind:/srv/conf->/etc/app", d.Mounts);
        Assert.Equal(1.5, d.CpuLimit);
        Assert.Equal(536870912, d.MemoryLimitBytes);
    }

    [Fact]
    public void Cpu_quota_also_counts_as_limit_and_no_limits_are_null()
    {
        var quota = DockerEngineClient.ParseDetails(JsonDocument.Parse("""{"HostConfig":{"CpuQuota":50000,"CpuPeriod":100000,"Memory":0}}""").RootElement);
        Assert.Equal(0.5, quota.CpuLimit);
        Assert.Null(quota.MemoryLimitBytes);
        Assert.Null(quota.RestartCount);
    }

    [Fact, Trait("Req", "RF041")]
    public async Task Inventory_carries_details_and_survives_inspect_failure()
    {
        var (client, handler) = Create();
        var item = Assert.Single(await client.ListContainersAsync(default));
        Assert.Equal("fiado", item.Details!.ComposeProject);

        handler.Routes.Remove($"GET /containers/{Id}/json");
        Assert.Null(Assert.Single(await client.ListContainersAsync(default)).Details);
    }

    private static byte[] Frame(byte stream, string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var header = new byte[8];
        header[0] = stream;
        header[4] = (byte)(payload.Length >> 24); header[5] = (byte)(payload.Length >> 16); header[6] = (byte)(payload.Length >> 8); header[7] = (byte)payload.Length;
        return [.. header, .. payload];
    }

    [Fact, Trait("Req", "RF038")]
    public void Multiplexed_logs_are_split_and_stderr_is_marked()
    {
        byte[] raw = [.. Frame(1, "2026-12-10T12:00:00Z iniciando\n"), .. Frame(2, "2026-12-10T12:00:01Z erro: falhou\n"), .. Frame(1, "parcial")[..6]];

        var text = DockerEngineClient.DemuxLogs(raw);

        Assert.Equal("2026-12-10T12:00:00Z iniciando\n[stderr] 2026-12-10T12:00:01Z erro: falhou\n", text);
    }

    [Fact, Trait("Req", "RF038")]
    public void Tty_logs_are_plain_text_and_long_logs_keep_the_end()
    {
        Assert.Equal("linha 1\nlinha 2\n", DockerEngineClient.DemuxLogs(Encoding.UTF8.GetBytes("linha 1\nlinha 2\n")));
        var big = string.Concat(Enumerable.Range(0, 20_000).Select(i => $"linha {i}\n"));
        var cut = DockerEngineClient.KeepTail(big, 1000);
        Assert.True(cut.Length <= 1000);
        Assert.EndsWith("linha 19999\n", cut);
        Assert.StartsWith("[...]", cut);
    }

    [Fact, Trait("Req", "RF038")]
    public async Task Logs_call_uses_tail_since_and_timestamps()
    {
        var (client, handler) = Create();
        var since = Now.AddMinutes(-30).ToUnixTimeSeconds();
        var path = $"GET /containers/{Id}/logs?stdout=true&stderr=true&timestamps=true&tail=100&since={since}";
        handler.Routes[path] = (HttpStatusCode.OK, "ok\n");

        var text = await client.GetLogsAsync(Id, 100, 30, Now, default);

        Assert.Equal("ok\n", text);
        Assert.Contains(path, handler.Calls);
    }

    [Fact, Trait("Req", "RF044")]
    public void Update_body_sets_only_what_changed_and_swap_is_twice_memory()
    {
        var body = DockerEngineClient.BuildUpdateBody(1.5, 512L * 1024 * 1024, "on-failure", 3);
        Assert.Equal(1_500_000_000L, body["NanoCpus"]);
        Assert.Equal(536870912L, body["Memory"]);
        Assert.Equal(1073741824L, body["MemorySwap"]);
        Assert.Equal("""{"Name":"on-failure","MaximumRetryCount":3}""", JsonSerializer.Serialize(body["RestartPolicy"]));

        Assert.Equal(["RestartPolicy"], DockerEngineClient.BuildUpdateBody(null, null, "always", 0).Keys);
    }

    [Fact, Trait("Req", "RF039")]
    public void Resources_join_volumes_and_networks_with_their_containers()
    {
        var volumes = JsonDocument.Parse("""{"Volumes":[{"Name":"dados","Driver":"local","Mountpoint":"/var/lib/docker/volumes/dados/_data"},{"Name":"orfao","Driver":"local","Mountpoint":"/x"}]}""").RootElement;
        var networks = JsonDocument.Parse("""[{"Name":"fiado_default","Driver":"bridge","Scope":"local","IPAM":{"Config":[{"Subnet":"172.20.0.0/16"}]}}]""").RootElement;
        var containers = JsonDocument.Parse("""[{"Names":["/fiado-api-1"],"Mounts":[{"Type":"volume","Name":"dados"}],"NetworkSettings":{"Networks":{"fiado_default":{}}}}]""").RootElement;

        var r = DockerEngineClient.BuildResources(volumes, networks, containers);

        Assert.Equal(["fiado-api-1"], r.Volumes.Single(v => v.Name == "dados").UsedBy);
        Assert.Empty(r.Volumes.Single(v => v.Name == "orfao").UsedBy);
        var n = Assert.Single(r.Networks);
        Assert.Equal("172.20.0.0/16", n.Subnet);
        Assert.Equal(["fiado-api-1"], n.Containers);
    }

    private sealed class FakeOps : IDockerOperations
    {
        public List<string> Calls { get; } = new();
        public Task<string> GetLogsAsync(string id, int tail, int? sinceMinutes, DateTimeOffset now, CancellationToken ct)
        { Calls.Add($"logs {tail} {sinceMinutes}"); return Task.FromResult("log"); }
        public Task<DockerResources> ListResourcesAsync(CancellationToken ct)
        { Calls.Add("resources"); return Task.FromResult(new DockerResources([], [])); }
        public Task UpdateAsync(string id, double? cpus, long? memoryBytes, string? restartPolicy, int maxRetries, CancellationToken ct)
        { Calls.Add($"update {cpus} {memoryBytes} {restartPolicy}"); return Task.CompletedTask; }
    }

    private static AgentCommandEnvelope Cmd(string type, object payload)
        => new(Guid.NewGuid(), type, JsonSerializer.Serialize(payload), Guid.NewGuid().ToString(), Now.AddMinutes(5));

    [Fact, Trait("Req", "RNF023")]
    public async Task Logs_and_resources_work_read_only_but_update_needs_operations_enabled()
    {
        var ops = new FakeOps();
        var dispatcher = new CommandDispatcher(DockerToolsCommandHandler.All(ops, allowOperations: false, () => Now), () => Now);

        var logs = await dispatcher.DispatchAsync(Cmd("ContainerLogs", new { containerId = Id, tail = 50, sinceMinutes = 10 }), default);
        var res = await dispatcher.DispatchAsync(Cmd("ListDockerResources", new { }), default);
        var upd = await dispatcher.DispatchAsync(Cmd("UpdateContainer", new { containerId = Id, cpus = 1.0 }), default);

        Assert.True(logs.Succeeded, logs.Error);
        Assert.Equal("log", logs.Result);
        Assert.True(res.Succeeded, res.Error);
        Assert.False(upd.Succeeded);
        Assert.Contains("desabilitadas", upd.Error);
        Assert.Equal(["logs 50 10", "resources"], ops.Calls);
    }

    [Fact, Trait("Req", "RF044")]
    public async Task Update_passes_the_settings_and_rejects_bad_ids()
    {
        var ops = new FakeOps();
        var dispatcher = new CommandDispatcher(DockerToolsCommandHandler.All(ops, allowOperations: true, () => Now), () => Now);

        var ok = await dispatcher.DispatchAsync(Cmd("UpdateContainer", new { containerId = Id, cpus = 1.5, memoryBytes = 1024L, restartPolicy = "always", maxRetries = 0 }), default);
        var bad = await dispatcher.DispatchAsync(Cmd("ContainerLogs", new { containerId = "../x", tail = 1 }), default);

        Assert.True(ok.Succeeded, ok.Error);
        Assert.Equal(["update 1.5 1024 always"], ops.Calls);
        Assert.False(bad.Succeeded);
    }
}
