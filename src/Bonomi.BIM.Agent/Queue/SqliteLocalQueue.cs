using Microsoft.Data.Sqlite;

namespace Bonomi.BIM.Agent.Queue;

public sealed record QueuedMessage(long Id, string Kind, string Payload, DateTimeOffset EnqueuedAt);

public interface ILocalQueue
{
    Task EnqueueAsync(string kind, string payload, CancellationToken ct);
    Task<IReadOnlyList<QueuedMessage>> PeekAsync(int max, CancellationToken ct);
    Task AckAsync(long id, CancellationToken ct);
    Task<int> CountAsync(CancellationToken ct);
}

/// <summary>
/// Fila local persistente (RF030, RNF009, CT011, CT012). Mantém pendências enquanto o BIM central está indisponível.
/// Limite de itens descarta primeiro os heartbeats mais antigos; resultados de operações nunca são descartados.
/// </summary>
public sealed class SqliteLocalQueue : ILocalQueue, IDisposable
{
    public const string HeartbeatKind = "heartbeat";
    private readonly SqliteConnection _conn;
    private readonly int _maxItems;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public SqliteLocalQueue(string path, int maxItems = 10_000)
    {
        _maxItems = maxItems;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _conn.Open();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS queue (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              kind TEXT NOT NULL,
              payload TEXT NOT NULL,
              enqueued_at TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();
    }

    public async Task EnqueueAsync(string kind, string payload, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var cmd = _conn.CreateCommand();
            cmd.CommandText = "INSERT INTO queue (kind, payload, enqueued_at) VALUES ($k, $p, $t)";
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$p", payload);
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);

            await using var trim = _conn.CreateCommand();
            trim.CommandText = """
                DELETE FROM queue WHERE id IN (
                  SELECT id FROM queue WHERE kind = $hb ORDER BY id
                  LIMIT max(0, (SELECT count(*) FROM queue) - $max))
                """;
            trim.Parameters.AddWithValue("$hb", HeartbeatKind);
            trim.Parameters.AddWithValue("$max", _maxItems);
            await trim.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<QueuedMessage>> PeekAsync(int max, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT id, kind, payload, enqueued_at FROM queue ORDER BY id LIMIT $max";
            cmd.Parameters.AddWithValue("$max", max);
            var list = new List<QueuedMessage>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new QueuedMessage(r.GetInt64(0), r.GetString(1), r.GetString(2), DateTimeOffset.Parse(r.GetString(3), System.Globalization.CultureInfo.InvariantCulture)));
            return list;
        }
        finally { _lock.Release(); }
    }

    public async Task AckAsync(long id, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM queue WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<int> CountAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM queue";
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }
        finally { _lock.Release(); }
    }

    public void Dispose()
    {
        _conn.Dispose();
        _lock.Dispose();
    }
}
