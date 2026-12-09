using System.Text.Json;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Agent.SqlServer.Sync;

/// <summary>
/// Ciclo de sincronização do agente (SDD §15.4). Busca as atribuições no BIM e guarda em disco; se o BIM não
/// responder, segue com a última cópia (RF098, CT011). Primário: envia backups. Secundário: restaura e reporta.
/// </summary>
public sealed class SyncAgentLoop(IShippingSource source, BackupShipper shipper, IReplicaRestorer? restorer, string stateDirectory,
    Action<string>? log = null)
{
    public const string CacheFile = "sync-assignments.json";
    public const int MaxPendingOperations = 500;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<Guid, List<SyncOperationReport>> _pending = new();
    private readonly Dictionary<string, string?> _lastShipError = new();

    public IReadOnlyDictionary<string, string?> LastShipErrors => _lastShipError;

    public async Task RunOnceAsync(ISyncGateway gateway, CancellationToken ct)
    {
        var assignments = await AssignmentsAsync(gateway, ct);
        foreach (var a in assignments)
        {
            if (a.Role == "Primary")
            {
                foreach (var db in a.Databases)
                {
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
            else if (a.Role == "Secondary")
            {
                if (restorer is null) { log?.Invoke($"Secundário do grupo {a.GroupName}, mas Agent:SqlServer:InboxDirectory não está configurado."); continue; }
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
                try
                {
                    await gateway.ReportSyncStatusAsync(new SyncStatusReport(a.GroupId, statuses, [.. pending, .. history]), ct);
                    pending.Clear();
                }
                catch (Exception ex) when (IsTransport(ex)) { /* fica para o próximo ciclo; o histórico vem do msdb de novo */ }
            }
        }
    }

    private async Task<IReadOnlyList<SyncAssignment>> AssignmentsAsync(ISyncGateway gateway, CancellationToken ct)
    {
        var path = Path.Combine(stateDirectory, CacheFile);
        try
        {
            var fresh = await gateway.GetSyncAssignmentsAsync(ct);
            Directory.CreateDirectory(stateDirectory);
            var tmp = path + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(fresh, Json), ct);
            File.Move(tmp, path, overwrite: true);
            return fresh;
        }
        catch (Exception ex) when (IsTransport(ex))
        {
            if (!File.Exists(path)) return [];
            try { return JsonSerializer.Deserialize<List<SyncAssignment>>(await File.ReadAllTextAsync(path, ct), Json) ?? []; }
            catch (JsonException) { return []; }
        }
    }

    private static bool IsTransport(Exception ex)
        => ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException { CancellationToken.IsCancellationRequested: false }
           || ex.GetType().Name == "RpcException";
}
