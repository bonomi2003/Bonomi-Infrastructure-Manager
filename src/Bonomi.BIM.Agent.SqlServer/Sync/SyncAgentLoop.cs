using System.Text.Json;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Agent.SqlServer.Sync;

/// <summary>
/// Ciclo de sincronização do agente (SDD §15.4, §16.8). Busca as atribuições no BIM e guarda em disco; se o BIM não
/// responder, segue com a última cópia (RF098, CT011). Primário: envia backups e diz se alcança o próprio SQL.
/// Secundário: restaura, reporta e sonda o primário. Testemunha: só sonda. Isolado (Fenced): põe os bancos em
/// READ_ONLY e não envia nada (CT013).
/// </summary>
public sealed class SyncAgentLoop(IShippingSource? source, BackupShipper shipper, IReplicaRestorer? restorer, string stateDirectory,
    Action<string>? log = null, IPrimaryProbe? probe = null, IFailoverSql? sql = null, FencedDatabases? fenced = null,
    Func<DateTimeOffset>? clock = null, IPeerShipper? peerShipper = null, TimeSpan? shipWait = null)
{
    /// <summary>
    /// SDD §37 (D72): quanto o ciclo espera pelos envios. Cada destino envia em paralelo; um envio que passar disso
    /// continua em segundo plano e o destino é pulado nos ciclos seguintes até terminar, sem segurar os outros.
    /// </summary>
    public static readonly TimeSpan DefaultShipWait = TimeSpan.FromSeconds(20);
    private readonly TimeSpan _shipWait = shipWait ?? DefaultShipWait;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> _inFlight = new();

    private volatile IReadOnlyList<SyncAssignment> _current = [];

    /// <summary>Últimas atribuições conhecidas: o receptor do envio direto autoriza por elas (SDD §23.3).</summary>
    public IReadOnlyList<SyncAssignment> CurrentAssignments => _current;

    public const string SelfFenceFile = "self-fenced.json";
    /// <summary>Sem atribuição fresca do BIM por este tempo, o primário isolado se põe em READ_ONLY (SDD §22.1).</summary>
    public static readonly TimeSpan Lease = Bonomi.BIM.Domain.Failover.AutomaticFailoverDecider.Lease;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private DateTimeOffset? _lastContact;
    private HashSet<Guid>? _selfFenced;
    public const string CacheFile = "sync-assignments.json";
    public const int MaxPendingOperations = 500;
    /// <summary>Falhas seguidas antes de votar "primário indisponível" (RF100).</summary>
    public const int FailuresForUnavailable = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<Guid, List<SyncOperationReport>> _pending = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _lastShipError = new();
    private readonly Dictionary<Guid, int> _probeFailures = new();
    private readonly HashSet<string> _fencedLogged = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, string?> LastShipErrors => _lastShipError;

    public async Task RunOnceAsync(ISyncGateway gateway, CancellationToken ct)
    {
        var (assignments, fresh) = await AssignmentsAsync(gateway, ct);
        _current = assignments;
        // Sem o BIM, os relatórios só esperariam o timeout do gRPC e atrasariam a checagem do arrendamento (§22.8).
        _offline = !fresh;
        var now = _clock();
        if (fresh || _lastContact is null) _lastContact = now; // ao iniciar, o arrendamento conta a partir de agora
        var selfFenced = await SelfFenceAsync(assignments, fresh, now, ct);
        fenced?.Set(assignments.Where(a => a.Role == "Fenced" || selfFenced.Contains(a.GroupId)).SelectMany(a => a.Databases));
        foreach (var a in assignments)
        {
            switch (a.Role)
            {
                case "Primary":
                    await RunPrimaryAsync(gateway, a, ct);
                    break;
                case "Secondary":
                    await RunSecondaryAsync(gateway, a, ct);
                    break;
                case "Witness":
                    await TryReportAsync(gateway, new SyncStatusReport(a.GroupId, [], [], Probe: await ProbeAsync(a, ct)), ct);
                    break;
                case "Fenced":
                    await FenceAsync(a, ct);
                    break;
            }
        }
    }

    private async Task RunPrimaryAsync(ISyncGateway gateway, SyncAssignment a, CancellationToken ct)
    {
        // O voto vem primeiro: com o SQL fora do ar o envio abaixo falha, e o BIM precisa saber disso (SDD §16.2).
        var reachable = sql is null || await sql.IsReachableAsync(ct);
        if (sql is not null) await TryReportAsync(gateway, new SyncStatusReport(a.GroupId, [], [], SqlReachable: reachable,
            SelfFenced: a.Automatic ? SelfFencedGroups.Contains(a.GroupId) : null), ct);
        if (source is null || !reachable) return;
        var started = new List<Task>();
        foreach (var db in a.Databases)
        {
            if (fenced?.Contains(db) == true) continue;
            var backups = await source.ListShippableAsync(db, ct);
            // Destinos com endpoint do agente vão direto por mTLS; os demais, pela pasta (SDD §23.2, D19).
            var targets = a.Targets is { Count: > 0 } t ? t : a.Destinations.Select(d => new ShippingTarget(Guid.Empty, d, null, null, null)).ToList();
            foreach (var target in targets)
            {
                var dest = target.AgentEndpoint ?? target.ShippingPath ?? "";
                var key = $"{db}->{dest}";
                if (_inFlight.TryGetValue(key, out var running) && !running.IsCompleted) continue; // ainda enviando (D72)
                var task = ShipOneAsync(a, db, target, dest, key, backups, ct);
                _inFlight[key] = task;
                started.Add(task);
            }
        }
        if (started.Count == 0) return;
        try { await Task.WhenAll(started).WaitAsync(_shipWait, ct); }
        catch (TimeoutException) { /* os lentos seguem em segundo plano */ }
    }

    private async Task ShipOneAsync(SyncAssignment a, string db, ShippingTarget target, string dest, string key,
        IReadOnlyList<ShippableBackup> backups, CancellationToken ct)
    {
        await Task.Yield();
        ShipResult r;
        try
        {
            r = target.AgentEndpoint is null ? await shipper.ShipAsync(db, backups, dest, ct)
                : peerShipper is null ? new ShipResult(0, "envio direto entre agentes não está disponível neste agente")
                : target.PeerAgentId is null || target.PeerThumbprint is null
                    ? new ShipResult(0, "o agente do secundário ainda não tem certificado mTLS vigente no BIM")
                    : await peerShipper.ShipAsync(target, a, db, backups, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex) { r = new ShipResult(0, ex.Message); }
        if (r.Error != _lastShipError.GetValueOrDefault(key) && r.Error is not null) log?.Invoke($"Envio de {db} para {dest}: {r.Error}");
        _lastShipError[key] = r.Error;
    }

    private async Task RunSecondaryAsync(ISyncGateway gateway, SyncAssignment a, CancellationToken ct)
    {
        var probeReport = await ProbeAsync(a, ct);
        if (restorer is null)
        {
            log?.Invoke($"Secundário do grupo {a.GroupName}, mas Agent:SqlServer:InboxDirectory não está configurado.");
            if (probeReport is not null) await TryReportAsync(gateway, new SyncStatusReport(a.GroupId, [], [], Probe: probeReport), ct);
            return;
        }
        var statuses = new List<ReplicaStatusReport>();
        var pending = _pending.TryGetValue(a.GroupId, out var p) ? p : _pending[a.GroupId] = new();
        var history = new List<SyncOperationReport>();
        foreach (var db in a.Databases)
        {
            var run = await restorer.RunAsync(db, db, a.IsPaused, ct);
            statuses.Add(run.Status);
            pending.AddRange(run.Operations.Where(o => o.Type == "Rejected"));
            history.AddRange(run.Operations.Where(o => o.Type != "Rejected"));
        }
        if (pending.Count > MaxPendingOperations) pending.RemoveRange(0, pending.Count - MaxPendingOperations);
        if (await TryReportAsync(gateway, new SyncStatusReport(a.GroupId, statuses, [.. pending, .. history], Probe: probeReport), ct))
            pending.Clear(); // senão fica para o próximo ciclo; o histórico vem do msdb de novo
    }

    private HashSet<Guid> SelfFencedGroups => _selfFenced ??= ReadSelfFenced();

    /// <summary>
    /// Auto-isolamento do primário de grupo automático (SDD §22.1, barreira 2): quando o BIM pede, ou quando passou o
    /// arrendamento sem falar com o BIM e nenhum secundário responde. Só volta a READ_WRITE com o BIM confirmando o papel.
    /// </summary>
    private async Task<HashSet<Guid>> SelfFenceAsync(IReadOnlyList<SyncAssignment> assignments, bool fresh, DateTimeOffset now, CancellationToken ct)
    {
        var set = SelfFencedGroups;
        var before = set.ToHashSet();
        foreach (var gid in set.Where(g => assignments.FirstOrDefault(a => a.GroupId == g) is not { Role: "Primary" }).ToList())
            set.Remove(gid); // papel mudou (Fenced/Secondary) ou grupo saiu: o fluxo normal assume
        foreach (var a in assignments.Where(a => a.Role == "Primary"))
        {
            var want = a.Automatic && (a.FenceRequested
                || now - _lastContact > Lease && !await AnyPeerReachableAsync(a.PeerEndpoints, ct));
            if (want)
            {
                if (set.Add(a.GroupId))
                    log?.Invoke($"Grupo {a.GroupName}: primário se isolando ({(a.FenceRequested ? "pedido do BIM" : "sem BIM e sem secundários")}); bancos em READ_ONLY.");
                await ApplyAsync(a.Databases, readOnly: true, ct);
            }
            else if (set.Contains(a.GroupId) && fresh)
            {
                if (await ApplyAsync(a.Databases, readOnly: false, ct))
                {
                    set.Remove(a.GroupId);
                    log?.Invoke($"Grupo {a.GroupName}: o BIM confirmou o papel de primário; bancos de volta a READ_WRITE.");
                }
            }
        }
        if (!set.SetEquals(before)) await WriteSelfFencedAsync(set, ct);
        return set;
    }

    /// <summary>Aplica READ_ONLY/READ_WRITE onde preciso. Devolve false se o SQL não respondeu (tenta no próximo ciclo).</summary>
    private async Task<bool> ApplyAsync(IReadOnlyList<string> databases, bool readOnly, CancellationToken ct)
    {
        if (sql is null) return true;
        try
        {
            if (!await sql.IsReachableAsync(ct)) return false;
            foreach (var db in databases)
            {
                var status = await sql.GetStatusAsync(db, ct);
                if (status is not { State: "ONLINE" } || status.ReadOnly == readOnly) continue;
                if (readOnly) await sql.SetReadOnlyAsync(db, ct);
                else await sql.SetReadWriteAsync(db, ct);
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"Auto-isolamento: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> AnyPeerReachableAsync(IReadOnlyList<string>? peers, CancellationToken ct)
    {
        if (probe is null || peers is null || peers.Count == 0) return false;
        foreach (var p in peers)
            if (await probe.CanConnectAsync(p, ct)) return true;
        return false;
    }

    private HashSet<Guid> ReadSelfFenced()
    {
        var path = Path.Combine(stateDirectory, SelfFenceFile);
        try { return File.Exists(path) ? JsonSerializer.Deserialize<HashSet<Guid>>(File.ReadAllText(path), Json) ?? [] : []; }
        catch (Exception ex) when (ex is JsonException or IOException) { return []; }
    }

    private async Task WriteSelfFencedAsync(HashSet<Guid> set, CancellationToken ct)
    {
        Directory.CreateDirectory(stateDirectory);
        var path = Path.Combine(stateDirectory, SelfFenceFile);
        await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(set, Json), ct);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>Antigo primário isolado: READ_ONLY WITH ROLLBACK IMMEDIATE em cada banco ainda gravável (CT013).</summary>
    private async Task FenceAsync(SyncAssignment a, CancellationToken ct)
    {
        if (sql is null) return;
        foreach (var db in a.Databases)
        {
            var status = await sql.GetStatusAsync(db, ct);
            if (status is { State: "ONLINE", ReadOnly: false })
            {
                await sql.SetReadOnlyAsync(db, ct);
                log?.Invoke($"Grupo {a.GroupName} (geração {a.Generation}): este servidor não é mais o primário; {db} posto em READ_ONLY.");
            }
            else if (_fencedLogged.Add($"{a.GroupId}:{db}"))
                log?.Invoke($"Grupo {a.GroupName} (geração {a.Generation}): servidor isolado; {db} fica sem escrita até a reconstrução.");
        }
    }

    private async Task<PrimaryProbeReport?> ProbeAsync(SyncAssignment a, CancellationToken ct)
    {
        if (probe is null || string.IsNullOrWhiteSpace(a.PrimaryEndpoint)) return null;
        var ok = await probe.CanConnectAsync(a.PrimaryEndpoint, ct);
        var failures = ok ? 0 : _probeFailures.GetValueOrDefault(a.GroupId) + 1;
        _probeFailures[a.GroupId] = failures;
        return new PrimaryProbeReport(failures >= FailuresForUnavailable, failures, DateTimeOffset.UtcNow);
    }

    private bool _offline;

    private async Task<bool> TryReportAsync(ISyncGateway gateway, SyncStatusReport report, CancellationToken ct)
    {
        if (_offline) return false;
        try
        {
            await gateway.ReportSyncStatusAsync(report, ct);
            return true;
        }
        catch (Exception ex) when (Transient.IsTransport(ex)) { return false; }
    }

    /// <summary>Atribuições frescas, ou a cópia em disco. Uma atribuição de geração menor que a já vista é ignorada.</summary>
    private async Task<(IReadOnlyList<SyncAssignment> Assignments, bool Fresh)> AssignmentsAsync(ISyncGateway gateway, CancellationToken ct)
    {
        var path = Path.Combine(stateDirectory, CacheFile);
        var cached = await ReadCacheAsync(path, ct);
        try
        {
            var fresh = (await gateway.GetSyncAssignmentsAsync(ct))
                .Select(f => cached.FirstOrDefault(c => c.GroupId == f.GroupId) is { } c && c.Generation > f.Generation ? c : f).ToList();
            Directory.CreateDirectory(stateDirectory);
            var tmp = path + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(fresh, Json), ct);
            File.Move(tmp, path, overwrite: true);
            return (fresh, true);
        }
        catch (Exception ex) when (Transient.IsTransport(ex))
        {
            return (cached, false);
        }
    }

    private static async Task<List<SyncAssignment>> ReadCacheAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<SyncAssignment>>(await File.ReadAllTextAsync(path, ct), Json) ?? []; }
        catch (JsonException) { return []; }
    }
}
