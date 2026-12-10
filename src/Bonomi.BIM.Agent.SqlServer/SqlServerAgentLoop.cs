using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.SqlServer;

public interface IDatabaseMonitor
{
    Task<IReadOnlyList<DatabaseReport>> CollectAsync(CancellationToken ct);
}

public interface IBackupExecutor
{
    Task<BackupReport> BackupAsync(string database, SqlBackupKind kind, CancellationToken ct, Guid? commandId = null);
    Task<LastBackups> GetLastBackupsAsync(string database, CancellationToken ct);
    string LocalPathOf(BackupReport report);
    /// <summary>Apaga os arquivos vencidos que a cadeia não precisa (RF072). Devolve os apagados.</summary>
    Task<IReadOnlyList<string>> ApplyRetentionAsync(string database, BackupPolicy policy, DateTimeOffset now, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary>Canal com o BIM central para o SQL Server (gRPC mTLS).</summary>
public interface ISqlGateway
{
    Task ReportDatabasesAsync(IReadOnlyList<DatabaseReport> databases, CancellationToken ct);
    Task ReportBackupAsync(BackupReport backup, CancellationToken ct);
    /// <summary>Política de backup por banco (SDD §19.2). Nulo: o BIM não envia política e vale a local.</summary>
    Task<IReadOnlyList<Bonomi.BIM.Contracts.Databases.AgentBackupPolicy>?> GetBackupPoliciesAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Bonomi.BIM.Contracts.Databases.AgentBackupPolicy>?>(null);
}

/// <summary>
/// Ponto único de execução de backups (agendados e manuais): um backup por vez, transferência verificada,
/// envio do resultado ao BIM e cache do último backup de cada tipo.
/// </summary>
public sealed class SqlBackupCoordinator(IBackupExecutor executor, BackupTransfer? transfer, Func<DateTimeOffset> clock)
{
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(60);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, LastBackups> _last = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _blockedUntil = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Resultados ainda não recebidos pelo BIM, em ordem (RF098): o backup não espera o BIM.</summary>
    private readonly Queue<BackupReport> _outbox = new();
    public const int MaxOutbox = 5000;

    public int Unreported { get { lock (_outbox) return _outbox.Count; } }

    /// <summary>Envia ao BIM os resultados pendentes, na ordem. Para no primeiro erro de transporte.</summary>
    public async Task FlushAsync(ISqlGateway gateway, CancellationToken ct)
    {
        while (true)
        {
            BackupReport next;
            lock (_outbox) { if (!_outbox.TryPeek(out next!)) return; }
            try { await gateway.ReportBackupAsync(next, ct); }
            catch (Exception ex) when (Transient.IsTransport(ex)) { return; }
            lock (_outbox) _outbox.Dequeue();
        }
    }

    public async Task<LastBackups> GetLastAsync(string database, CancellationToken ct)
    {
        if (_last.TryGetValue(database, out var known)) return known;
        return _last[database] = await executor.GetLastBackupsAsync(database, ct);
    }

    public bool IsBlocked(string database) => _blockedUntil.TryGetValue(database, out var until) && clock() < until;

    /// <summary>Limpeza de retenção, serializada com os backups para não apagar um arquivo em uso.</summary>
    public async Task<IReadOnlyList<string>> ApplyRetentionAsync(string database, BackupPolicy policy, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await executor.ApplyRetentionAsync(database, policy, clock(), ct); }
        finally { _gate.Release(); }
    }

    public async Task<BackupReport> RunAsync(ISqlGateway gateway, string database, SqlBackupKind kind, Guid? commandId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var report = await executor.BackupAsync(database, kind, ct, commandId);
            if (report.Succeeded)
            {
                var last = _last.TryGetValue(database, out var l) ? l : new LastBackups(null, null);
                _last[database] = kind switch
                {
                    SqlBackupKind.Full => last with { Full = report.FinishedAt },
                    SqlBackupKind.Differential => last with { Differential = report.FinishedAt },
                    SqlBackupKind.Monthly => last with { Monthly = report.FinishedAt },
                    _ => last with { Log = report.FinishedAt },
                };
                _blockedUntil.Remove(database);
                if (transfer is not null)
                {
                    var error = await transfer.TransferAsync(executor.LocalPathOf(report), database, report.Sha256!, ct);
                    if (error is not null) report = report with { TransferError = error };
                }
            }
            else _blockedUntil[database] = clock() + RetryAfterFailure;

            lock (_outbox)
            {
                _outbox.Enqueue(report);
                while (_outbox.Count > MaxOutbox) _outbox.Dequeue();
            }
            await FlushAsync(gateway, ct);
            return report;
        }
        finally { _gate.Release(); }
    }
}

/// <summary>Monitoramento periódico e backups agendados (SDD §14.2–14.3). Roda fora do ciclo de heartbeat.</summary>
public sealed class SqlServerAgentLoop(
    IDatabaseMonitor monitor, SqlBackupCoordinator coordinator, BackupPolicy policy, bool automaticBackups,
    IReadOnlyCollection<string> onlyDatabases, Func<DateTimeOffset> clock, TimeSpan monitorInterval, Sync.FencedDatabases? fenced = null,
    BackupPolicySource? policies = null, Action<string, Exception>? onRetentionError = null)
{
    public static readonly TimeSpan RetentionInterval = TimeSpan.FromHours(1);
    private readonly BackupPolicySource _policies = policies ?? new BackupPolicySource(policy, null, clock, TimeSpan.MaxValue);
    private readonly Dictionary<string, DateTimeOffset> _lastRetention = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _lastMonitor;
    private IReadOnlyList<DatabaseReport> _databases = [];
    private bool _inventoryUnsent;

    /// <summary>
    /// Backup automático é opt-in por banco (SDD §30, D55): ligado no painel do BIM (política do banco) ou listado em
    /// Agent:SqlServer:Databases ("*" = todos). Sem nenhum dos dois, o banco só é monitorado.
    /// </summary>
    private bool IsListed(string database)
        => onlyDatabases.Any(n => n == "*" || string.Equals(n, database, StringComparison.OrdinalIgnoreCase));

    /// <summary>Com o BIM fora do ar, monitoramento e backups seguem; os relatórios vão quando ele voltar (RF098, CT011).</summary>
    public async Task RunOnceAsync(ISqlGateway gateway, CancellationToken ct)
    {
        var now = clock();
        if (_lastMonitor is null || now - _lastMonitor >= monitorInterval)
        {
            _databases = await monitor.CollectAsync(ct);
            _lastMonitor = now;
            _inventoryUnsent = true;
        }
        if (_inventoryUnsent)
        {
            try
            {
                await gateway.ReportDatabasesAsync(_databases, ct);
                _inventoryUnsent = false;
            }
            catch (Exception ex) when (Transient.IsTransport(ex)) { }
        }
        await coordinator.FlushAsync(gateway, ct);

        if (!automaticBackups) return;
        if (policies is not null) await policies.RefreshAsync(gateway, ct);
        foreach (var db in _databases.Where(d => d.State == "ONLINE" && fenced?.Contains(d.Name) != true
                     && (IsListed(d.Name) || _policies.For(d.Name).AutomaticEnabled)))
        {
            if (coordinator.IsBlocked(db.Name)) continue;
            var dbPolicy = _policies.For(db.Name);
            var last = await coordinator.GetLastAsync(db.Name, ct);
            foreach (var kind in BackupScheduler.Due(dbPolicy, db.RecoveryModel, last, clock()))
                await coordinator.RunAsync(gateway, db.Name, kind, null, ct);

            if (!dbPolicy.RetentionEnabled
                || (_lastRetention.TryGetValue(db.Name, out var lastRun) && clock() - lastRun < RetentionInterval)) continue;
            _lastRetention[db.Name] = clock();
            try { await coordinator.ApplyRetentionAsync(db.Name, dbPolicy, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { onRetentionError?.Invoke(db.Name, ex); }
        }
    }
}

/// <summary>Falhas de comunicação com o BIM (rede, TLS, gRPC Unavailable/DeadlineExceeded): o agente segue com o trabalho local.</summary>
public static class Transient
{
    public static bool IsTransport(Exception ex)
        => ex is HttpRequestException or IOException or TimeoutException or System.Net.Sockets.SocketException
           || (ex is OperationCanceledException oce && !oce.CancellationToken.IsCancellationRequested)
           || (ex.GetType().FullName == "Grpc.Core.RpcException" && ex.GetType().GetProperty("StatusCode")?.GetValue(ex)?.ToString() is "Unavailable" or "DeadlineExceeded" or "Internal" or "Unknown");
}
