using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Agent.SqlServer.Sync;

/// <summary>Canal das rotas SQL. Resposta nula: o BIM é de uma versão sem esse recurso.</summary>
public interface ISqlRouteGateway
{
    Task<IReadOnlyList<SqlRoute>?> SyncSqlRoutesAsync(IReadOnlyList<SqlRouteStatus> statuses, CancellationToken ct);
}

/// <summary>
/// Endereço SQL fixo (SDD §41): mantém uma porta em 127.0.0.1 por rota e aponta cada uma para o primário informado pelo BIM.
/// A última rota fica em disco: sem o BIM, e logo depois de reiniciar, o encaminhamento segue com ela (D87).
/// Não é seguro para chamadas simultâneas; quem chama é um único ciclo.
/// </summary>
public sealed class SqlRouter(string stateDirectory, IPrimaryProbe probe, Action<string>? log = null, Func<DateTimeOffset>? clock = null) : IAsyncDisposable
{
    public const string CacheFile = "sql-routes.json";
    /// <summary>De quanto em quanto tempo testa o acesso ao SQL de todos os membros (D90).</summary>
    public static readonly TimeSpan CandidateInterval = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Active(SqlRoute Route, SqlPortForwarder Forwarder);

    private readonly Dictionary<Guid, Active> _routes = new();
    private readonly ConcurrentDictionary<string, bool> _reachable = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private DateTimeOffset? _candidatesCheckedAt;

    public IReadOnlyList<IPEndPoint> ListeningOn => _routes.Values.Select(r => r.Forwarder.LocalEndPoint).OfType<IPEndPoint>().ToList();

    /// <summary>Abre as portas da última rota conhecida, antes de falar com o BIM.</summary>
    public async Task StartAsync(CancellationToken ct) => Apply(await ReadCacheAsync(ct));

    public async Task RunOnceAsync(ISqlRouteGateway? gateway, CancellationToken ct)
    {
        foreach (var r in _routes.Values) r.Forwarder.EnsureListening(); // porta que estava ocupada
        if (gateway is null) return;
        if (_candidatesCheckedAt is not { } at || _clock() - at >= CandidateInterval)
        {
            await CheckAsync(Candidates(), ct);
            _candidatesCheckedAt = _clock();
        }
        try
        {
            if (await gateway.SyncSqlRoutesAsync(Statuses(), ct) is not { } fresh) return;
            if (!Apply(fresh)) return;
            await WriteCacheAsync(ct);
            await CheckAsync(Candidates().Where(c => !_reachable.ContainsKey(c)), ct);
            await gateway.SyncSqlRoutesAsync(Statuses(), ct); // confirma já, sem esperar o próximo ciclo (D89)
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && Transient.IsTransport(ex)) { /* a rota atual continua (D87) */ }
    }

    public IReadOnlyList<SqlRouteStatus> Statuses() => _routes.Values.Select(r => new SqlRouteStatus(
        r.Route.GroupId, r.Route.Port, r.Route.Generation, r.Route.Endpoint, r.Forwarder.LocalEndPoint is not null, r.Forwarder.Error,
        r.Forwarder.ActiveConnections, r.Route.Candidates.Where(c => !_reachable.GetValueOrDefault(c)).ToList())).ToList();

    /// <summary>Devolve true se alguma rota mudou.</summary>
    private bool Apply(IReadOnlyList<SqlRoute> fresh)
    {
        var changed = false;
        foreach (var gone in _routes.Where(r => fresh.All(f => f.GroupId != r.Key)).ToList())
        {
            gone.Value.Forwarder.Dispose();
            _routes.Remove(gone.Key);
            log?.Invoke($"Endereço SQL fixo 127.0.0.1:{gone.Value.Route.Port} desligado pelo BIM.");
            changed = true;
        }
        foreach (var f in fresh)
        {
            var current = _routes.GetValueOrDefault(f.GroupId);
            if (current is not null && f.Generation < current.Route.Generation) continue; // resposta antiga
            var route = f with { Endpoint = f.Endpoint ?? current?.Route.Endpoint };
            if (current is not null && Same(current.Route, route)) continue;
            changed = true;
            if (current is not null && current.Route.Port != route.Port) { current.Forwarder.Dispose(); current = null; }
            var forwarder = current?.Forwarder ?? new SqlPortForwarder(route.Port, log);
            if (forwarder.Target != route.Endpoint)
                log?.Invoke($"Endereço SQL fixo 127.0.0.1:{route.Port} encaminha para {route.Endpoint} (geração {route.Generation}).");
            forwarder.SetTarget(route.Endpoint);
            forwarder.EnsureListening();
            _routes[route.GroupId] = new Active(route, forwarder);
        }
        return changed;
    }

    private static bool Same(SqlRoute a, SqlRoute b) => a.Port == b.Port && a.Endpoint == b.Endpoint && a.Generation == b.Generation
        && a.Candidates.SequenceEqual(b.Candidates);

    private IEnumerable<string> Candidates() => _routes.Values.SelectMany(r => r.Route.Candidates).Distinct(StringComparer.OrdinalIgnoreCase);

    private Task CheckAsync(IEnumerable<string> endpoints, CancellationToken ct)
        => Task.WhenAll(endpoints.ToList().Select(async e => _reachable[e] = await probe.CanConnectAsync(e, ct)));

    private async Task WriteCacheAsync(CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(stateDirectory);
            var path = Path.Combine(stateDirectory, CacheFile);
            await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(_routes.Values.Select(r => r.Route), Json), ct);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Não consegui gravar {CacheFile}: {ex.Message}. A rota vale até o agente reiniciar.");
        }
    }

    private async Task<IReadOnlyList<SqlRoute>> ReadCacheAsync(CancellationToken ct)
    {
        var path = Path.Combine(stateDirectory, CacheFile);
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<SqlRoute>>(await File.ReadAllTextAsync(path, ct), Json) ?? []; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Não consegui ler {CacheFile}: {ex.Message}. Esperando o BIM para abrir o endereço SQL fixo.");
            return [];
        }
    }

    public ValueTask DisposeAsync()
    {
        foreach (var r in _routes.Values) r.Forwarder.Dispose();
        _routes.Clear();
        return ValueTask.CompletedTask;
    }
}
