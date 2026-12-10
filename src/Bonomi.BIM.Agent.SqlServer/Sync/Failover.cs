using Bonomi.BIM.Contracts.Sync;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using Bonomi.BIM.Contracts.Failover;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer.Sync;

/// <summary>Sonda do primário para o quórum (SDD §16.2): conexão TCP ao endpoint SQL.</summary>
public interface IPrimaryProbe
{
    Task<bool> CanConnectAsync(string endpoint, CancellationToken ct);
}

public sealed class TcpPrimaryProbe(TimeSpan? timeout = null) : IPrimaryProbe
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(3);

    public async Task<bool> CanConnectAsync(string endpoint, CancellationToken ct)
    {
        var i = endpoint.LastIndexOf(':');
        if (i <= 0 || !int.TryParse(endpoint[(i + 1)..], CultureInfo.InvariantCulture, out var port)) return false;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(endpoint[..i], port, cts.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }
}

/// <summary>Bancos que o agente isolou (papel Fenced): não recebem backup automático nem são enviados.</summary>
public sealed class FencedDatabases
{
    private readonly ConcurrentDictionary<string, byte> _names = new(StringComparer.OrdinalIgnoreCase);

    public bool Contains(string database) => _names.ContainsKey(database);
    public IReadOnlyCollection<string> Names => _names.Keys.ToList();

    public void Set(IEnumerable<string> databases)
    {
        var wanted = databases.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var old in _names.Keys.Where(k => !wanted.Contains(k)).ToList()) _names.TryRemove(old, out _);
        foreach (var db in wanted) _names.TryAdd(db, 0);
    }
}

public sealed record DatabaseStatus(string State, bool ReadOnly, string UserAccess);

/// <summary>Operações de SQL Server do failover (SDD §16.4). Todas idempotentes.</summary>
public interface IFailoverSql
{
    Task<bool> IsReachableAsync(CancellationToken ct);
    Task<DatabaseStatus?> GetStatusAsync(string database, CancellationToken ct);
    /// <summary>READ_ONLY WITH ROLLBACK IMMEDIATE: derruba as conexões abertas e impede novas gravações (CT013).</summary>
    Task SetReadOnlyAsync(string database, CancellationToken ct);
    /// <summary>Desfaz o auto-isolamento de um falso alarme (SDD §22.5).</summary>
    Task SetReadWriteAsync(string database, CancellationToken ct);
    Task RecoverAsync(string database, CancellationToken ct);
    /// <summary>Cópia COPY_ONLY para análise das transações divergentes (seção 8.5) e DROP do banco. Devolve o arquivo.</summary>
    Task<string?> PreserveAndDropAsync(string database, string serverDirectory, CancellationToken ct);
}

public sealed class SqlFailoverExecutor(string connectionString) : IFailoverSql
{
    public async Task<bool> IsReachableAsync(CancellationToken ct)
    {
        try
        {
            var b = new SqlConnectionStringBuilder(connectionString) { ConnectTimeout = 5 };
            await using var c = new SqlConnection(b.ConnectionString);
            await c.OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT 1", c);
            await cmd.ExecuteScalarAsync(ct);
            return true;
        }
        catch (SqlException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    public async Task<DatabaseStatus?> GetStatusAsync(string database, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT state_desc, is_read_only, user_access_desc FROM sys.databases WHERE name = @n AND database_id > 4", c);
        cmd.Parameters.AddWithValue("@n", database);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new DatabaseStatus(r.GetString(0), r.GetBoolean(1), r.GetString(2)) : null;
    }

    public async Task SetReadOnlyAsync(string database, CancellationToken ct)
        => await ExecAsync($"ALTER DATABASE {Quote(database)} SET READ_ONLY WITH ROLLBACK IMMEDIATE", ct);

    public async Task SetReadWriteAsync(string database, CancellationToken ct)
        => await ExecAsync($"ALTER DATABASE {Quote(database)} SET READ_WRITE WITH ROLLBACK IMMEDIATE", ct);

    public async Task RecoverAsync(string database, CancellationToken ct)
    {
        await ExecAsync($"RESTORE DATABASE {Quote(database)} WITH RECOVERY", ct);
        // O tail-log do outro lado foi feito em SINGLE_USER e a opção viaja no log: o banco promovido volta a aceitar todos.
        await ExecAsync($"ALTER DATABASE {Quote(database)} SET MULTI_USER", ct);
    }

    public async Task<string?> PreserveAndDropAsync(string database, string serverDirectory, CancellationToken ct)
    {
        var status = await GetStatusAsync(database, ct);
        if (status is null) return null;
        string? file = null;
        if (status.State == "ONLINE")
        {
            var sep = serverDirectory.Contains('\\') ? '\\' : '/';
            var dir = $"{serverDirectory.TrimEnd('/', '\\')}{sep}preserved";
            file = $"{dir}{sep}{SqlBackupExecutor.SafeName(database)}_DIVERGENTE_{DateTime.UtcNow:yyyyMMddHHmmss}.bak";
            await ExecAsync("EXEC master.sys.xp_create_subdir @d", ct, ("@d", dir));
            await ExecAsync($"BACKUP DATABASE {Quote(database)} TO DISK = @p WITH COPY_ONLY, CHECKSUM, INIT", ct, ("@p", file));
            await ExecAsync($"ALTER DATABASE {Quote(database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", ct);
        }
        await ExecAsync($"DROP DATABASE {Quote(database)}", ct);
        return file;
    }

    private async Task ExecAsync(string sql, CancellationToken ct, params (string Name, object Value)[] p)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = (int)SqlBackupExecutor.CommandTimeout.TotalSeconds };
        foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }
}

public sealed class FailoverActionException(string message) : Exception(message);

/// <summary>
/// O que o agente faz nos comandos de failover (SDD §16.4). Cada método é idempotente: repetir depois de uma
/// interrupção não refaz nada que já aconteceu (CT024).
/// </summary>
public sealed class FailoverActions(IFailoverSql sql, IShippingSource? source, BackupShipper shipper, IReplicaRestorer? restorer,
    Func<string, CancellationToken, Task<(bool Ok, string? Error)>> tailLog, string serverBackupDirectory, IPeerShipper? peerShipper = null)
{
    /// <summary>Troca planejada: tail-log NORECOVERY (o banco vira RESTORING) e envio ao alvo. Devolve o último LSN por banco.</summary>
    public async Task<Dictionary<string, string>> FenceAsync(FenceCommandPayload p, CancellationToken ct)
    {
        if (source is null) throw new FailoverActionException("Módulo de backup indisponível neste agente.");
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var db in p.Databases)
        {
            var status = await sql.GetStatusAsync(db, ct) ?? throw new FailoverActionException($"Banco {db} não existe no primário.");
            if (status.State == "ONLINE")
            {
                var (ok, error) = await tailLog(db, ct);
                if (!ok) throw new FailoverActionException($"Tail-log de {db} falhou: {error}");
            }
            else if (status.State != "RESTORING") throw new FailoverActionException($"Banco {db} está {status.State}.");

            var backups = await source.ListShippableAsync(db, ct);
            ShipResult ship;
            if (p.Target is { AgentEndpoint: not null } target)
            {
                if (peerShipper is null) throw new FailoverActionException("Este agente não tem o envio direto habilitado.");
                var assignment = new SyncAssignment(p.GroupId, "", "Primary", p.Databases, [], false, 0, p.Generation);
                ship = await peerShipper.ShipAsync(target, assignment, db, backups, ct);
            }
            else ship = await shipper.ShipAsync(db, backups, p.Destination, ct);
            if (ship.Error is not null) throw new FailoverActionException($"Envio de {db} falhou: {ship.Error}");
            var last = backups.Where(b => !b.Manifest.IsFull).MaxBy(b => b.Manifest.LastLsn)
                ?? throw new FailoverActionException($"Nenhum backup de log de {db} para enviar.");
            result[db] = last.Manifest.LastLsn.ToString("0", CultureInfo.InvariantCulture);
        }
        return result;
    }

    /// <summary>Aplica tudo o que está na pasta de entrada, mesmo com o grupo pausado.</summary>
    public async Task<Dictionary<string, ReplicaPoint>> ApplyAsync(ApplyLogsPayload p, CancellationToken ct)
    {
        if (restorer is null) throw new FailoverActionException("Pasta de entrada não configurada neste agente (Agent:SqlServer:InboxDirectory).");
        var result = new Dictionary<string, ReplicaPoint>(StringComparer.OrdinalIgnoreCase);
        foreach (var db in p.Databases)
        {
            var status = await sql.GetStatusAsync(db, ct);
            if (status?.State == "ONLINE") { result[db] = new ReplicaPoint(null, null); continue; } // já promovido: retomada
            var run = await restorer.RunAsync(db, db, paused: false, ct);
            if (run.Status.LastError is { } error) throw new FailoverActionException($"{db}: {error}");
            if (run.Status.RestoredLsn is null) throw new FailoverActionException($"{db}: réplica sem restauração ({run.Status.BlockReason ?? "sem backup completo"}).");
            if (p.RequiredLsns?.GetValueOrDefault(db) is { } required
                && decimal.Parse(required, CultureInfo.InvariantCulture) is var min && run.Status.RestoredLsn < min)
                throw new FailoverActionException($"{db}: réplica em {run.Status.RestoredLsn:0}, falta chegar a {required}.");
            result[db] = new ReplicaPoint(run.Status.RestoredLsn.Value.ToString("0", CultureInfo.InvariantCulture), run.Status.LastRestoredBackupFinishedAt);
        }
        return result;
    }

    public async Task<string> PromoteAsync(DatabasesPayload p, CancellationToken ct)
    {
        var done = new List<string>();
        foreach (var db in p.Databases)
        {
            var status = await sql.GetStatusAsync(db, ct) ?? throw new FailoverActionException($"Banco {db} não existe na réplica.");
            if (status.State == "RESTORING") await sql.RecoverAsync(db, ct);
            else if (status.State != "ONLINE") throw new FailoverActionException($"Banco {db} está {status.State}.");
            done.Add($"{db} ONLINE");
        }
        return string.Join("; ", done);
    }

    public async Task<string> ValidateAsync(DatabasesPayload p, CancellationToken ct)
    {
        var done = new List<string>();
        foreach (var db in p.Databases)
        {
            var s = await sql.GetStatusAsync(db, ct) ?? throw new FailoverActionException($"Banco {db} não existe.");
            if (s.State != "ONLINE" || s.ReadOnly || s.UserAccess != "MULTI_USER")
                throw new FailoverActionException($"Banco {db}: {s.State}{(s.ReadOnly ? " READ_ONLY" : "")} {s.UserAccess}.");
            done.Add($"{db} ONLINE READ_WRITE");
        }
        return string.Join("; ", done);
    }

    /// <summary>Reconstrução: guarda uma cópia do antigo primário e remove o banco para a réplica nascer de novo.</summary>
    public async Task<string> PreserveAndDropAsync(DatabasesPayload p, CancellationToken ct)
    {
        var done = new List<string>();
        foreach (var db in p.Databases)
        {
            var file = await sql.PreserveAndDropAsync(db, serverBackupDirectory, ct);
            if (restorer is not null) await restorer.ClearInboxAsync(db, ct);
            done.Add(file is null ? $"{db}: já removido" : $"{db}: cópia em {file}");
        }
        return string.Join("; ", done);
    }
}
