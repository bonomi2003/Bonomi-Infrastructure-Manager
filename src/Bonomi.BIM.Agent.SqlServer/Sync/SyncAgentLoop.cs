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
    Action<string>? log = null, IPrimaryProbe? probe = null, IFailoverSql? sql = null, FencedDatabases? fenced = null)
{
    public const string CacheFile = "sync-assignments.json";
    public const int MaxPendingOperations = 500;
    /// <summary>Falhas seguidas antes de votar "primário indisponível" (RF100).</summary>
    public const int FailuresForUnavailable = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<Guid, List<SyncOperationReport>> _pending = new();
    private readonly Dictionary<string, string?> _lastShipError = new();
    private readonly Dictionary<Guid, int> _probeFailures = new();
    private readonly HashSet<string> _fencedLogged = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, string?> LastShipErrors => _lastShipError;

    public async Task RunOnceAsync(ISyncGateway gateway, CancellationToken ct)
    {
        var assignments = await AssignmentsAsync(gateway, ct);
        fenced?.Set(assignments.Where(a => a.Role == "Fenced").SelectMany(a => a.Databases));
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
        if (sql is not null) await TryReportAsync(gateway, new SyncStatusReport(a.GroupId, [], [], SqlReachable: reachable), ct);
        if (source is null || !reachable) return;
        foreach (var db in a.Databases)
        {
            if (fenced?.Contains(db) == true) continue;
            var backups = await source.ListShippableAsync(db, ct);
            foreach (var dest in a.Destinations)
            {
                var r = await shipper.ShipAsync(db, backups, dest, ct);
                var key = $"{db}->{dest}";
                if (r.Error != _lastShipError.GetValueOrDefault(key) && r.Error is not null) log?.Invoke($"Envio de {db} para {dest}: {r.Error}");
                _lastShipError[key] = r.Error;
            }
        }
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

    private static async Task<bool> TryReportAsync(ISyncGateway gateway, SyncStatusReport report, CancellationToken ct)
    {
        try
        {
            await gateway.ReportSyncStatusAsync(report, ct);
            return true;
        }
        catch (Exception ex) when (Transient.IsTransport(ex)) { return false; }
    }

    /// <summary>Atribuições frescas, ou a cópia em disco. Uma atribuição de geração menor que a já vista é ignorada.</summary>
    private async Task<IReadOnlyList<SyncAssignment>> AssignmentsAsync(ISyncGateway gateway, CancellationToken ct)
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
            return fresh;
        }
        catch (Exception ex) when (Transient.IsTransport(ex))
        {
            return cached;
        }
    }

    private static async Task<List<SyncAssignment>> ReadCacheAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<SyncAssignment>>(await File.ReadAllTextAsync(path, ct), Json) ?? []; }
        catch (JsonException) { return []; }
    }
}
