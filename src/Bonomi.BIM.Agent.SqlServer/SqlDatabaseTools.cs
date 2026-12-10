using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer;

/// <summary>Erro de validação ou de regra numa ferramenta de banco; a mensagem vai para o usuário.</summary>
public sealed class SqlToolException(string message) : Exception(message);

public sealed record QueryStat(
    string Text, string? Database, long Executions, long TotalCpuMs, long TotalDurationMs, long TotalLogicalReads,
    double AvgCpuMs, double AvgDurationMs, double AvgLogicalReads, DateTimeOffset? LastExecution);

public sealed record BlockingSession(
    int SessionId, int BlockedBy, bool IsHeadBlocker, string? Login, string? Host, string? Program, string? Database,
    string? WaitType, int WaitSeconds, string? Status, string? Text);

public sealed record DeadlockProcess(string Id, bool Victim, string? Database, string? Login, string? Host, string? Text);

public sealed record DeadlockReport(DateTimeOffset At, IReadOnlyList<DeadlockProcess> Processes);

/// <summary>Ferramentas de banco do agente (SDD §25): diagnóstico, correção de opções e criação de banco.</summary>
public interface ISqlDatabaseTools
{
    Task<IReadOnlyList<QueryStat>> QueriesAsync(string orderBy, CancellationToken ct);
    Task<IReadOnlyList<BlockingSession>> BlockingAsync(CancellationToken ct);
    Task<IReadOnlyList<DeadlockReport>> DeadlocksAsync(CancellationToken ct);
    Task<IReadOnlyList<string>> FixOptionsAsync(string database, CancellationToken ct);
    Task<string> CreateAsync(string name, string recoveryModel, string? collation, CancellationToken ct);
}

public sealed partial class SqlDatabaseTools(string connectionString) : ISqlDatabaseTools
{
    public const int TopQueries = 20;
    public const int MaxDeadlocks = 20;
    public const int MaxText = 1000;
    private static readonly string[] SystemDatabases = ["master", "model", "msdb", "tempdb"];
    private static readonly string[] RecoveryModels = ["FULL", "SIMPLE", "BULK_LOGGED"];

    [GeneratedRegex("^[A-Za-z0-9_-]{1,100}$")] private static partial Regex NameRegex();
    [GeneratedRegex("^[A-Za-z0-9_]{1,128}$")] private static partial Regex CollationRegex();

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    private static string? Cut(string? text)
    {
        if (text is null) return null;
        text = text.Trim();
        return text.Length <= MaxText ? text : text[..MaxText];
    }

    public async Task<IReadOnlyList<QueryStat>> QueriesAsync(string orderBy, CancellationToken ct)
    {
        var order = orderBy?.ToLowerInvariant() switch
        {
            "cpu" => "qs.total_worker_time",
            "duration" => "qs.total_elapsed_time",
            "reads" => "qs.total_logical_reads",
            _ => throw new SqlToolException("Ordenação inválida: use cpu, duration ou reads."),
        };
        var sql = $"""
            SELECT TOP ({TopQueries})
                   SUBSTRING(st.text, qs.statement_start_offset / 2 + 1,
                     (CASE qs.statement_end_offset WHEN -1 THEN DATALENGTH(st.text) ELSE qs.statement_end_offset END - qs.statement_start_offset) / 2 + 1),
                   DB_NAME(CAST(pa.value AS int)), qs.execution_count,
                   qs.total_worker_time / 1000, qs.total_elapsed_time / 1000, qs.total_logical_reads, qs.last_execution_time
            FROM sys.dm_exec_query_stats qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
            OUTER APPLY (SELECT value FROM sys.dm_exec_plan_attributes(qs.plan_handle) WHERE attribute = 'dbid') pa
            WHERE st.text NOT LIKE '%bim-diagnostico%' -- exclui esta própria consulta
            ORDER BY {order} DESC;
            """;
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<QueryStat>();
        while (await r.ReadAsync(ct))
        {
            var exec = r.GetInt64(2);
            var cpu = r.GetInt64(3);
            var dur = r.GetInt64(4);
            var reads = r.GetInt64(5);
            var n = Math.Max(exec, 1);
            list.Add(new QueryStat(Cut(r.IsDBNull(0) ? "" : r.GetString(0))!, r.IsDBNull(1) ? null : r.GetString(1), exec, cpu, dur, reads,
                Math.Round((double)cpu / n, 2), Math.Round((double)dur / n, 2), Math.Round((double)reads / n, 2),
                r.IsDBNull(6) ? null : new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(6), DateTimeKind.Local))));
        }
        return list;
    }

    private const string BlockingSql = """
        WITH q AS (SELECT session_id, blocking_session_id, wait_type, wait_time, database_id, status
                   FROM sys.dm_exec_requests WHERE session_id <> @@SPID)
        SELECT s.session_id, ISNULL(q.blocking_session_id, 0), s.login_name, s.host_name, s.program_name,
               DB_NAME(COALESCE(q.database_id, s.database_id)), q.wait_type, ISNULL(q.wait_time, 0) / 1000,
               ISNULL(q.status, s.status), ib.event_info
        FROM sys.dm_exec_sessions s
        LEFT JOIN q ON q.session_id = s.session_id
        OUTER APPLY sys.dm_exec_input_buffer(s.session_id, NULL) ib -- o lote enviado, não a forma parametrizada
        WHERE s.session_id IN (SELECT session_id FROM q WHERE blocking_session_id <> 0)
           OR s.session_id IN (SELECT blocking_session_id FROM q WHERE blocking_session_id <> 0)
        ORDER BY s.session_id;
        """;

    public async Task<IReadOnlyList<BlockingSession>> BlockingAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand(BlockingSql, c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<BlockingSession>();
        while (await r.ReadAsync(ct))
        {
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            rows.Add(new BlockingSession(r.GetInt16(0), r.GetInt16(1), false, S(2), S(3), S(4), S(5), S(6), r.GetInt32(7), S(8), Cut(S(9))));
        }
        return Chain(rows);
    }

    /// <summary>Marca como cabeça quem bloqueia outros sem estar bloqueado.</summary>
    public static IReadOnlyList<BlockingSession> Chain(IReadOnlyList<BlockingSession> rows)
    {
        var blockers = rows.Where(x => x.BlockedBy != 0).Select(x => x.BlockedBy).ToHashSet();
        return rows.Select(x => x with { IsHeadBlocker = x.BlockedBy == 0 && blockers.Contains(x.SessionId) }).ToList();
    }

    private const string RingBufferSql = """
        SELECT CAST(t.target_data AS nvarchar(max))
        FROM sys.dm_xe_session_targets t
        JOIN sys.dm_xe_sessions s ON s.address = t.event_session_address
        WHERE s.name = 'system_health' AND t.target_name = 'ring_buffer';
        """;

    private const string FileSql = """
        SELECT TOP (200) CAST(event_data AS nvarchar(max))
        FROM sys.fn_xe_file_target_read_file('system_health*.xel', NULL, NULL, NULL)
        WHERE object_name = 'xml_deadlock_report'
        ORDER BY timestamp_utc DESC;
        """;

    public async Task<IReadOnlyList<DeadlockReport>> DeadlocksAsync(CancellationToken ct)
    {
        var events = new List<XElement>();
        await using var c = await OpenAsync(ct);
        await using (var cmd = new SqlCommand(RingBufferSql, c) { CommandTimeout = 60 })
        {
            if (await cmd.ExecuteScalarAsync(ct) is string xml && xml.Length > 0)
                events.AddRange(XDocument.Parse(xml).Root!.Elements("event"));
        }
        try
        {
            await using var cmd = new SqlCommand(FileSql, c) { CommandTimeout = 60 };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) events.Add(XElement.Parse(r.GetString(0)));
        }
        catch (SqlException) { /* arquivo do system_health indisponível: fica só o ring buffer */ }
        return ParseDeadlocks(events);
    }

    /// <summary>Converte eventos xml_deadlock_report do system_health, sem repetir o mesmo deadlock das duas fontes.</summary>
    public static IReadOnlyList<DeadlockReport> ParseDeadlocks(IEnumerable<XElement> events)
    {
        var seen = new HashSet<string>();
        var list = new List<DeadlockReport>();
        foreach (var e in events.Where(e => (string?)e.Attribute("name") == "xml_deadlock_report"))
        {
            var deadlock = e.Descendants("deadlock").FirstOrDefault();
            if (deadlock is null) continue;
            var at = DateTimeOffset.TryParse((string?)e.Attribute("timestamp"), out var t) ? t : DateTimeOffset.MinValue;
            var victims = deadlock.Element("victim-list")?.Elements("victimProcess").Select(v => (string?)v.Attribute("id")).ToHashSet() ?? [];
            var processes = deadlock.Element("process-list")?.Elements("process").Select(p => new DeadlockProcess(
                (string?)p.Attribute("id") ?? "",
                victims.Contains((string?)p.Attribute("id")),
                (string?)p.Attribute("currentdbname"),
                (string?)p.Attribute("loginname"),
                (string?)p.Attribute("hostname"),
                Cut(p.Element("inputbuf")?.Value))).ToList() ?? [];
            var key = at.ToString("O") + "|" + string.Join(",", processes.Select(p => p.Id));
            if (!seen.Add(key)) continue;
            list.Add(new DeadlockReport(at, processes));
        }
        return list.OrderByDescending(d => d.At).Take(MaxDeadlocks).ToList();
    }

    private const string OptionsSql = "SELECT is_auto_close_on, is_auto_shrink_on, page_verify_option_desc FROM sys.databases WHERE name = @n AND database_id > 4;";

    public async Task<IReadOnlyList<string>> FixOptionsAsync(string database, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(database) || database.Length > 128) throw new SqlToolException("Banco não informado.");
        await using var c = await OpenAsync(ct);
        bool autoClose, autoShrink;
        string? pageVerify;
        await using (var cmd = new SqlCommand(OptionsSql, c))
        {
            cmd.Parameters.AddWithValue("@n", database);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new SqlToolException($"O banco {database} não existe nesta instância.");
            (autoClose, autoShrink, pageVerify) = (r.GetBoolean(0), r.GetBoolean(1), r.IsDBNull(2) ? null : r.GetString(2));
        }
        var changes = new List<string>();
        if (autoClose) changes.Add("AUTO_CLOSE OFF");
        if (autoShrink) changes.Add("AUTO_SHRINK OFF");
        if (pageVerify != "CHECKSUM") changes.Add("PAGE_VERIFY CHECKSUM");
        foreach (var change in changes) await AlterAsync(c, database, change, ct);
        return changes;
    }

    /// <summary>Só aceita as opções fixas desta lista; o nome do banco passa por QUOTENAME no servidor.</summary>
    private static async Task AlterAsync(SqlConnection c, string database, string option, CancellationToken ct)
    {
        string[] allowed = ["AUTO_CLOSE OFF", "AUTO_SHRINK OFF", "PAGE_VERIFY CHECKSUM", "RECOVERY FULL", "RECOVERY SIMPLE", "RECOVERY BULK_LOGGED"];
        if (!allowed.Contains(option)) throw new SqlToolException("Opção não permitida.");
        await using var cmd = new SqlCommand("DECLARE @sql nvarchar(400) = N'ALTER DATABASE ' + QUOTENAME(@n) + N' SET ' + @o + N' WITH NO_WAIT;'; EXEC sp_executesql @sql;", c) { CommandTimeout = 120 };
        cmd.Parameters.AddWithValue("@n", database);
        cmd.Parameters.AddWithValue("@o", option);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Valida antes de tocar no SQL: nome, modelo e collation; a collation precisa existir na instância.</summary>
    public static (string Name, string Model, string? Collation) Validate(string name, string recoveryModel, string? collation)
    {
        name = (name ?? "").Trim();
        if (!NameRegex().IsMatch(name)) throw new SqlToolException("Nome inválido: use letras, números, _ ou -, até 100 caracteres.");
        if (SystemDatabases.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new SqlToolException("Não é permitido usar o nome de um banco de sistema.");
        var model = (recoveryModel ?? "").Trim().ToUpperInvariant();
        if (!RecoveryModels.Contains(model)) throw new SqlToolException("Modelo de recuperação inválido: use FULL, SIMPLE ou BULK_LOGGED.");
        collation = string.IsNullOrWhiteSpace(collation) ? null : collation.Trim();
        if (collation is not null && !CollationRegex().IsMatch(collation)) throw new SqlToolException("Collation inválida.");
        return (name, model, collation);
    }

    public async Task<string> CreateAsync(string name, string recoveryModel, string? collation, CancellationToken ct)
    {
        (name, var model, collation) = Validate(name, recoveryModel, collation);
        await using var c = await OpenAsync(ct);
        await using (var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.databases WHERE name = @n;", c))
        {
            cmd.Parameters.AddWithValue("@n", name);
            if ((int)(await cmd.ExecuteScalarAsync(ct))! > 0) throw new SqlToolException($"O banco {name} já existe.");
        }
        if (collation is not null)
        {
            await using var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.fn_helpcollations() WHERE name = @c;", c);
            cmd.Parameters.AddWithValue("@c", collation);
            if ((int)(await cmd.ExecuteScalarAsync(ct))! == 0) throw new SqlToolException($"A collation {collation} não existe nesta instância.");
        }
        await using (var cmd = new SqlCommand(
            "DECLARE @sql nvarchar(400) = N'CREATE DATABASE ' + QUOTENAME(@n) + CASE WHEN @c IS NULL THEN N'' ELSE N' COLLATE ' + @c END + N';'; EXEC sp_executesql @sql;", c) { CommandTimeout = 300 })
        {
            cmd.Parameters.AddWithValue("@n", name);
            cmd.Parameters.AddWithValue("@c", (object?)collation ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await AlterAsync(c, name, "RECOVERY " + model, ct);
        await AlterAsync(c, name, "AUTO_CLOSE OFF", ct);
        await AlterAsync(c, name, "PAGE_VERIFY CHECKSUM", ct);
        return $"Banco {name} criado (recuperação {model}{(collation is null ? "" : ", collation " + collation)}, AUTO_CLOSE OFF, PAGE_VERIFY CHECKSUM).";
    }
}
