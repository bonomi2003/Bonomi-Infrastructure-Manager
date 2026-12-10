using System.IO.Pipes;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Docker;

public interface IDockerEngine
{
    Task<IReadOnlyList<ContainerReport>> ListContainersAsync(CancellationToken ct);

    /// <summary>Executa start/stop/restart. Retorna false quando o container já estava no estado desejado (HTTP 304).</summary>
    Task<bool> ExecuteAsync(string action, string containerId, CancellationToken ct);
}

public sealed class DockerEngineException(string message) : Exception(message);

/// <summary>Logs, volumes/redes e edição (SDD §24). Separado de <see cref="IDockerEngine"/> para o inventário seguir simples.</summary>
public interface IDockerOperations
{
    Task<string> GetLogsAsync(string containerId, int tail, int? sinceMinutes, DateTimeOffset now, CancellationToken ct);
    Task<DockerResources> ListResourcesAsync(CancellationToken ct);
    Task UpdateAsync(string containerId, double? cpus, long? memoryBytes, string? restartPolicy, int maxRetries, CancellationToken ct);
}

public sealed record DockerVolume(string Name, string? Driver, string? Mountpoint, IReadOnlyList<string> UsedBy);
public sealed record DockerNetwork(string Name, string? Driver, string? Scope, string? Subnet, IReadOnlyList<string> Containers);
public sealed record DockerResources(IReadOnlyList<DockerVolume> Volumes, IReadOnlyList<DockerNetwork> Networks);

/// <summary>
/// Cliente mínimo do Docker Engine API sobre o socket local (SDD §13.2, D4). Nunca usa TCP:
/// Linux <c>/var/run/docker.sock</c>, Windows <c>\\.\pipe\docker_engine</c>.
/// </summary>
public sealed partial class DockerEngineClient(HttpClient http) : IDockerEngine, IDockerOperations
{
    private static readonly HashSet<string> Actions = new(StringComparer.Ordinal) { "start", "stop", "restart", "remove" };
    private const int MaxStatsInParallel = 8;
    private const int MaxInspectInParallel = 4;
    /// <summary>Limite do resultado de uma operação no BIM (DockerService.MaxLargeResult).</summary>
    public const int MaxLogChars = 60_000;

    public static string DefaultEndpoint => OperatingSystem.IsWindows() ? "npipe://./pipe/docker_engine" : "unix:///var/run/docker.sock";

    /// <summary>HttpClient que conecta no socket local indicado por <paramref name="endpoint"/> (unix:// ou npipe://).</summary>
    public static HttpClient CreateHttpClient(string endpoint)
    {
        var uri = new Uri(endpoint);
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = uri.Scheme switch
            {
                "unix" => async (_, ct) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(uri.AbsolutePath), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); throw; }
                },
                "npipe" => async (_, ct) =>
                {
                    var pipe = new NamedPipeClientStream(".", uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Last(),
                        PipeDirection.InOut, PipeOptions.Asynchronous);
                    await pipe.ConnectAsync(2000, ct);
                    return pipe;
                },
                _ => throw new ArgumentException("Endpoint do Docker deve ser unix:// ou npipe://.", nameof(endpoint))
            }
        };
        return new HttpClient(handler) { BaseAddress = new Uri("http://docker/"), Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task<IReadOnlyList<ContainerReport>> ListContainersAsync(CancellationToken ct)
    {
        using var resp = await http.GetAsync("containers/json?all=true", ct);
        await EnsureSuccess(resp, ct);
        var items = await resp.Content.ReadFromJsonAsync<List<ListItem>>(ct) ?? [];

        using var gate = new SemaphoreSlim(MaxStatsInParallel);
        using var inspectGate = new SemaphoreSlim(MaxInspectInParallel);
        var tasks = items.Where(i => IsValidId(i.Id)).Select(async i =>
        {
            (double? Cpu, long? Mem) stats = (null, null);
            if (string.Equals(i.State, "running", StringComparison.OrdinalIgnoreCase))
            {
                await gate.WaitAsync(ct);
                try { stats = await TryStatsAsync(i.Id!, ct); }
                finally { gate.Release(); }
            }
            ContainerReportDetails? details;
            await inspectGate.WaitAsync(ct);
            try { details = await TryInspectAsync(i.Id!, ct); }
            finally { inspectGate.Release(); }
            return new ContainerReport(i.Id!, (i.Names?.FirstOrDefault() ?? "").TrimStart('/'), i.Image ?? "", i.State, i.Status,
                null, stats.Cpu, stats.Mem, details);
        });
        return await Task.WhenAll(tasks);
    }

    public async Task<bool> ExecuteAsync(string action, string containerId, CancellationToken ct)
    {
        if (!Actions.Contains(action)) throw new ArgumentException($"Ação Docker não suportada: {action}", nameof(action));
        if (!IsValidId(containerId)) throw new ArgumentException("Identificador de container inválido.", nameof(containerId));

        using var resp = action == "remove"
            ? await http.DeleteAsync($"containers/{containerId}", ct) // sem force: o Docker recusa se estiver rodando
            : await http.PostAsync($"containers/{containerId}/{action}", content: null, ct);
        if (resp.StatusCode == HttpStatusCode.NotModified) return false;
        await EnsureSuccess(resp, ct);
        return true;
    }

    public static bool IsValidId(string? id) => id is not null && HexId().IsMatch(id);

    /// <summary>CPU% como o docker stats: delta do container / delta do sistema × CPUs × 100. Memória sem cache de arquivos.</summary>
    public static (double? Cpu, long? Mem) ParseStats(JsonElement s)
    {
        double? cpu = null;
        long? mem = null;
        if (s.TryGetProperty("cpu_stats", out var c) && s.TryGetProperty("precpu_stats", out var p)
            && TryLong(c, "cpu_usage", "total_usage", out var total) && TryLong(p, "cpu_usage", "total_usage", out var preTotal)
            && c.TryGetProperty("system_cpu_usage", out var sys) && p.TryGetProperty("system_cpu_usage", out var preSys))
        {
            var cpuDelta = total - preTotal;
            var sysDelta = sys.GetInt64() - preSys.GetInt64();
            var cpus = c.TryGetProperty("online_cpus", out var n) ? n.GetInt32() : 1;
            if (sysDelta > 0 && cpuDelta >= 0) cpu = Math.Round((double)cpuDelta / sysDelta * cpus * 100.0, 2);
        }
        if (s.TryGetProperty("memory_stats", out var m) && m.TryGetProperty("usage", out var usage))
        {
            var cache = m.TryGetProperty("stats", out var st) && st.TryGetProperty("inactive_file", out var inactive) ? inactive.GetInt64() : 0;
            mem = Math.Max(0, usage.GetInt64() - cache);
        }
        return (cpu, mem);
    }

    private async Task<(double?, long?)> TryStatsAsync(string id, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync($"containers/{id}/stats?stream=false", ct);
            if (!resp.IsSuccessStatusCode) return (null, null);
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return ParseStats(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException) { return (null, null); }
    }

    private async Task<ContainerReportDetails?> TryInspectAsync(string id, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync($"containers/{id}/json", ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return ParseDetails(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Campos do inventário a partir do inspect (SDD §24, D22).</summary>
    public static ContainerReportDetails ParseDetails(JsonElement c)
    {
        int? restarts = c.TryGetProperty("RestartCount", out var rc) && rc.ValueKind == JsonValueKind.Number ? rc.GetInt32() : null;
        string? policy = null, project = null, service = null, ports = null, networks = null, mounts = null;
        double? cpu = null;
        long? memory = null;
        if (c.TryGetProperty("HostConfig", out var hc) && hc.ValueKind == JsonValueKind.Object)
        {
            if (hc.TryGetProperty("RestartPolicy", out var rp) && Str(rp, "Name") is { Length: > 0 } name)
                policy = name == "on-failure" && rp.TryGetProperty("MaximumRetryCount", out var max) && max.GetInt32() > 0 ? $"{name}:{max.GetInt32()}" : name;
            if (hc.TryGetProperty("NanoCpus", out var nano) && nano.ValueKind == JsonValueKind.Number && nano.GetInt64() > 0)
                cpu = Math.Round(nano.GetInt64() / 1e9, 3);
            else if (hc.TryGetProperty("CpuQuota", out var quota) && hc.TryGetProperty("CpuPeriod", out var period)
                     && quota.ValueKind == JsonValueKind.Number && period.ValueKind == JsonValueKind.Number && quota.GetInt64() > 0 && period.GetInt64() > 0)
                cpu = Math.Round((double)quota.GetInt64() / period.GetInt64(), 3);
            if (hc.TryGetProperty("Memory", out var mem) && mem.ValueKind == JsonValueKind.Number && mem.GetInt64() > 0) memory = mem.GetInt64();
        }
        if (c.TryGetProperty("Config", out var cfg) && cfg.TryGetProperty("Labels", out var labels) && labels.ValueKind == JsonValueKind.Object)
        {
            project = Str(labels, "com.docker.compose.project");
            service = Str(labels, "com.docker.compose.service");
        }
        if (c.TryGetProperty("NetworkSettings", out var ns) && ns.ValueKind == JsonValueKind.Object)
        {
            if (ns.TryGetProperty("Ports", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                var list = new List<string>();
                foreach (var port in p.EnumerateObject())
                {
                    if (port.Value.ValueKind != JsonValueKind.Array || port.Value.GetArrayLength() == 0) { list.Add(port.Name); continue; }
                    foreach (var b in port.Value.EnumerateArray())
                    {
                        var ip = Str(b, "HostIp");
                        list.Add($"{(string.IsNullOrEmpty(ip) ? "" : ip + ":")}{Str(b, "HostPort")}->{port.Name}");
                    }
                }
                ports = list.Count == 0 ? null : string.Join(", ", list.Distinct());
            }
            if (ns.TryGetProperty("Networks", out var n) && n.ValueKind == JsonValueKind.Object)
                networks = string.Join(", ", n.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal)) is { Length: > 0 } nets ? nets : null;
        }
        if (c.TryGetProperty("Mounts", out var m) && m.ValueKind == JsonValueKind.Array)
            mounts = string.Join(", ", m.EnumerateArray().Select(x =>
                $"{Str(x, "Type")}:{(Str(x, "Type") == "volume" ? Str(x, "Name") : Str(x, "Source"))}->{Str(x, "Destination")}")) is { Length: > 0 } ms ? ms : null;
        return new ContainerReportDetails(restarts, policy, project, service, ports, networks, mounts, cpu, memory);
    }

    private static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---------- Logs (D20) ----------

    public async Task<string> GetLogsAsync(string containerId, int tail, int? sinceMinutes, DateTimeOffset now, CancellationToken ct)
    {
        if (!IsValidId(containerId)) throw new ArgumentException("Identificador de container inválido.", nameof(containerId));
        var url = $"containers/{containerId}/logs?stdout=true&stderr=true&timestamps=true&tail={Math.Clamp(tail, 1, 2000)}"
            + (sinceMinutes is { } m ? $"&since={now.AddMinutes(-m).ToUnixTimeSeconds()}" : "");
        using var resp = await http.GetAsync(url, ct);
        await EnsureSuccess(resp, ct);
        var raw = await resp.Content.ReadAsByteArrayAsync(ct);
        return KeepTail(DemuxLogs(raw), MaxLogChars);
    }

    /// <summary>Separa o fluxo multiplexado do Docker (cabeçalho de 8 bytes: fluxo, 3 zeros, tamanho big-endian). Com TTY o texto vem puro.</summary>
    public static string DemuxLogs(byte[] raw)
    {
        static bool IsHeader(byte[] b, int i) => i + 8 <= b.Length && b[i] is 0 or 1 or 2 && b[i + 1] == 0 && b[i + 2] == 0 && b[i + 3] == 0;
        if (!IsHeader(raw, 0)) return System.Text.Encoding.UTF8.GetString(raw);
        var sb = new System.Text.StringBuilder();
        var pos = 0;
        while (IsHeader(raw, pos))
        {
            var size = (raw[pos + 4] << 24) | (raw[pos + 5] << 16) | (raw[pos + 6] << 8) | raw[pos + 7];
            if (size < 0 || pos + 8 + size > raw.Length) break; // quadro incompleto no fim
            var text = System.Text.Encoding.UTF8.GetString(raw, pos + 8, size);
            if (raw[pos] == 2)
                foreach (var line in text.Split('\n'))
                {
                    if (line.Length == 0) continue;
                    sb.Append("[stderr] ").Append(line).Append('\n');
                }
            else sb.Append(text);
            pos += 8 + size;
        }
        return sb.ToString();
    }

    /// <summary>Mantém o fim do log (as linhas mais novas) dentro do limite, começando numa linha inteira.</summary>
    public static string KeepTail(string text, int max)
    {
        if (text.Length <= max) return text;
        const string marker = "[...]\n";
        var start = text.Length - (max - marker.Length);
        var nl = text.IndexOf('\n', start);
        if (nl >= 0 && nl + 1 < text.Length) start = nl + 1;
        return marker + text[start..];
    }

    // ---------- Volumes e redes (D24) ----------

    public async Task<DockerResources> ListResourcesAsync(CancellationToken ct)
    {
        using var v = await http.GetAsync("volumes", ct);
        await EnsureSuccess(v, ct);
        using var n = await http.GetAsync("networks", ct);
        await EnsureSuccess(n, ct);
        using var c = await http.GetAsync("containers/json?all=true", ct);
        await EnsureSuccess(c, ct);
        using var vd = await JsonDocument.ParseAsync(await v.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        using var nd = await JsonDocument.ParseAsync(await n.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        using var cd = await JsonDocument.ParseAsync(await c.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return BuildResources(vd.RootElement, nd.RootElement, cd.RootElement);
    }

    public static DockerResources BuildResources(JsonElement volumes, JsonElement networks, JsonElement containers)
    {
        var byVolume = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var byNetwork = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (containers.ValueKind == JsonValueKind.Array)
            foreach (var c in containers.EnumerateArray())
            {
                var name = c.TryGetProperty("Names", out var names) && names.ValueKind == JsonValueKind.Array && names.GetArrayLength() > 0
                    ? (names[0].GetString() ?? "").TrimStart('/') : "";
                if (c.TryGetProperty("Mounts", out var mounts) && mounts.ValueKind == JsonValueKind.Array)
                    foreach (var m in mounts.EnumerateArray())
                        if (Str(m, "Type") == "volume" && Str(m, "Name") is { } vol)
                            (byVolume.TryGetValue(vol, out var l) ? l : byVolume[vol] = []).Add(name);
                if (c.TryGetProperty("NetworkSettings", out var ns) && ns.TryGetProperty("Networks", out var nets) && nets.ValueKind == JsonValueKind.Object)
                    foreach (var net in nets.EnumerateObject())
                        (byNetwork.TryGetValue(net.Name, out var l) ? l : byNetwork[net.Name] = []).Add(name);
            }
        var vols = new List<DockerVolume>();
        if (volumes.TryGetProperty("Volumes", out var vs) && vs.ValueKind == JsonValueKind.Array)
            foreach (var v in vs.EnumerateArray())
                if (Str(v, "Name") is { } name)
                    vols.Add(new DockerVolume(name, Str(v, "Driver"), Str(v, "Mountpoint"), byVolume.GetValueOrDefault(name)?.Order().ToList() ?? []));
        var nets2 = new List<DockerNetwork>();
        if (networks.ValueKind == JsonValueKind.Array)
            foreach (var n in networks.EnumerateArray())
                if (Str(n, "Name") is { } name)
                {
                    string? subnet = null;
                    if (n.TryGetProperty("IPAM", out var ipam) && ipam.TryGetProperty("Config", out var cfg) && cfg.ValueKind == JsonValueKind.Array)
                        subnet = string.Join(", ", cfg.EnumerateArray().Select(x => Str(x, "Subnet")).Where(x => x is not null)) is { Length: > 0 } sn ? sn : null;
                    nets2.Add(new DockerNetwork(name, Str(n, "Driver"), Str(n, "Scope"), subnet, byNetwork.GetValueOrDefault(name)?.Order().ToList() ?? []));
                }
        return new DockerResources(vols.OrderBy(v => v.Name, StringComparer.Ordinal).ToList(), nets2.OrderBy(n => n.Name, StringComparer.Ordinal).ToList());
    }

    // ---------- Edição (D26) ----------

    public async Task UpdateAsync(string containerId, double? cpus, long? memoryBytes, string? restartPolicy, int maxRetries, CancellationToken ct)
    {
        if (!IsValidId(containerId)) throw new ArgumentException("Identificador de container inválido.", nameof(containerId));
        using var resp = await http.PostAsJsonAsync($"containers/{containerId}/update", BuildUpdateBody(cpus, memoryBytes, restartPolicy, maxRetries), ct);
        await EnsureSuccess(resp, ct);
    }

    /// <summary>Só o que muda; swap = 2× a memória, como no <c>docker run</c>.</summary>
    public static Dictionary<string, object> BuildUpdateBody(double? cpus, long? memoryBytes, string? restartPolicy, int maxRetries)
    {
        var body = new Dictionary<string, object>();
        if (cpus is { } c) body["NanoCpus"] = (long)Math.Round(c * 1e9);
        if (memoryBytes is { } m) { body["Memory"] = m; body["MemorySwap"] = m * 2; }
        if (restartPolicy is { } p) body["RestartPolicy"] = new RestartPolicyBody(p, p == "on-failure" ? maxRetries : 0);
        return body;
    }

    private sealed record RestartPolicyBody(string Name, int MaximumRetryCount);

    private static bool TryLong(JsonElement e, string a, string b, out long value)
    {
        value = 0;
        if (!e.TryGetProperty(a, out var x) || !x.TryGetProperty(b, out var y)) return false;
        value = y.GetInt64();
        return true;
    }

    private static async Task EnsureSuccess(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        var message = "";
        try { message = (await resp.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("message").GetString() ?? ""; }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
        throw new DockerEngineException($"Docker Engine respondeu {(int)resp.StatusCode}: {message}");
    }

    private sealed record ListItem(string? Id, string[]? Names, string? Image, string? State, string? Status);

    [GeneratedRegex("^[0-9a-f]{12,64}$")]
    private static partial Regex HexId();
}
