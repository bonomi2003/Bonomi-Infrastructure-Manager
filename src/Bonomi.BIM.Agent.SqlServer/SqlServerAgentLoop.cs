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
}

/// <summary>Canal com o BIM central para o SQL Server (gRPC mTLS).</summary>
public interface ISqlGateway
{
    Task ReportDatabasesAsync(IReadOnlyList<DatabaseReport> databases, CancellationToken ct);
    Task ReportBackupAsync(BackupReport backup, CancellationToken ct);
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

    public async Task<LastBackups> GetLastAsync(string database, CancellationToken ct)
    {
        if (_last.TryGetValue(database, out var known)) return known;
        return _last[database] = await executor.GetLastBackupsAsync(database, ct);
    }

    public bool IsBlocked(string database) => _blockedUntil.TryGetValue(database, out var until) && clock() < until;

    public async Task<BackupReport> RunAsync(ISqlGateway gateway, string database, SqlBackupKind kind, Guid? commandId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var report = await executor.BackupAsync(database, kind, ct, commandId);
            if (report.Succeeded)
            {
                var last = _last.TryGetValue(database, out var l) ? l : new LastBackups(null, null);
                _last[database] = kind == SqlBackupKind.Full ? last with { Full = report.FinishedAt } : last with { Log = report.FinishedAt };
                _blockedUntil.Remove(database);
                if (transfer is not null)
                {
                    var error = await transfer.TransferAsync(executor.LocalPathOf(report), database, report.Sha256!, ct);
                    if (error is not null) report = report with { TransferError = error };
                }
            }
            else _blockedUntil[database] = clock() + RetryAfterFailure;

            await gateway.ReportBackupAsync(report, ct);
            return report;
        }
        finally { _gate.Release(); }
    }
}

/// <summary>Monitoramento periódico e backups agendados (SDD §14.2–14.3). Roda fora do ciclo de heartbeat.</summary>
public sealed class SqlServerAgentLoop(
    IDatabaseMonitor monitor, SqlBackupCoordinator coordinator, BackupPolicy policy, bool automaticBackups,
    IReadOnlyCollection<string> onlyDatabases, Func<DateTimeOffset> clock, TimeSpan monitorInterval)
{
    private DateTimeOffset? _lastMonitor;
    private IReadOnlyList<DatabaseReport> _databases = [];

    public async Task RunOnceAsync(ISqlGateway gateway, CancellationToken ct)
    {
        var now = clock();
        if (_lastMonitor is null || now - _lastMonitor >= monitorInterval)
        {
            _databases = await monitor.CollectAsync(ct);
            await gateway.ReportDatabasesAsync(_databases, ct);
            _lastMonitor = now;
        }

        if (!automaticBackups) return;
        foreach (var db in _databases.Where(d => d.State == "ONLINE"
                     && (onlyDatabases.Count == 0 || onlyDatabases.Contains(d.Name, StringComparer.OrdinalIgnoreCase))))
        {
            if (coordinator.IsBlocked(db.Name)) continue;
            var last = await coordinator.GetLastAsync(db.Name, ct);
            foreach (var kind in BackupScheduler.Due(policy, db.RecoveryModel, last, clock()))
                await coordinator.RunAsync(gateway, db.Name, kind, null, ct);
        }
    }
}
