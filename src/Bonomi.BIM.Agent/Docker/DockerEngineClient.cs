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

/// <summary>
/// Cliente mínimo do Docker Engine API sobre o socket local (SDD §13.2, D4). Nunca usa TCP:
/// Linux <c>/var/run/docker.sock</c>, Windows <c>\\.\pipe\docker_engine</c>.
/// </summary>
public sealed partial class DockerEngineClient(HttpClient http) : IDockerEngine
{
    private static readonly HashSet<string> Actions = new(StringComparer.Ordinal) { "start", "stop", "restart", "remove" };
    private const int MaxStatsInParallel = 8;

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
        var tasks = items.Where(i => IsValidId(i.Id)).Select(async i =>
        {
            (double? Cpu, long? Mem) stats = (null, null);
            if (string.Equals(i.State, "running", StringComparison.OrdinalIgnoreCase))
            {
                await gate.WaitAsync(ct);
                try { stats = await TryStatsAsync(i.Id!, ct); }
                finally { gate.Release(); }
            }
            return new ContainerReport(i.Id!, (i.Names?.FirstOrDefault() ?? "").TrimStart('/'), i.Image ?? "", i.State, i.Status,
                null, stats.Cpu, stats.Mem);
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
