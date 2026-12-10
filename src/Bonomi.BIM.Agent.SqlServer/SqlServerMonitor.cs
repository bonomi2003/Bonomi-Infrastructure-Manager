using Bonomi.BIM.Contracts.Agents;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer;

/// <summary>Inventário e métricas da instância (SDD §14.2, opções e bloqueio §25). Exige VIEW SERVER STATE.</summary>
public sealed class SqlServerMonitor(string connectionString) : IDatabaseMonitor
{
    private const string InstanceSql = """
        SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50)),
               CAST(SERVERPROPERTY('Edition') AS nvarchar(100)),
               CAST(SERVERPROPERTY('EngineEdition') AS int),
               CAST(ISNULL(SERVERPROPERTY('InstanceName'), 'MSSQLSERVER') AS nvarchar(128));
        """;

    private const string DatabasesSql = """
        SELECT d.name, d.state_desc, d.recovery_model_desc,
               ISNULL((SELECT SUM(CAST(f.size AS bigint)) * 8192 FROM sys.master_files f WHERE f.database_id = d.database_id AND f.type = 0), 0),
               ISNULL((SELECT SUM(CAST(f.size AS bigint)) * 8192 FROM sys.master_files f WHERE f.database_id = d.database_id AND f.type = 1), 0),
               (SELECT TOP 1 CAST(pc.cntr_value AS bigint) * 1024 FROM sys.dm_os_performance_counters pc
                 WHERE pc.object_name LIKE '%:Databases%' AND RTRIM(pc.counter_name) = 'Log File(s) Used Size (KB)'
                   AND RTRIM(pc.instance_name) = d.name),
               (SELECT COUNT(*) FROM sys.dm_exec_sessions s WHERE s.database_id = d.database_id AND s.is_user_process = 1),
               d.is_auto_close_on, d.is_auto_shrink_on, d.page_verify_option_desc,
               (SELECT COUNT(*) FROM sys.dm_exec_requests q WHERE q.database_id = d.database_id AND q.blocking_session_id <> 0),
               ISNULL((SELECT MAX(q.wait_time) / 1000 FROM sys.dm_exec_requests q WHERE q.database_id = d.database_id AND q.blocking_session_id <> 0), 0)
        FROM sys.databases d
        WHERE d.database_id > 4
        ORDER BY d.name;
        """;

    public async Task<IReadOnlyList<DatabaseReport>> CollectAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        string version, edition, instance;
        int engineEdition;
        await using (var cmd = new SqlCommand(InstanceSql, conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            (version, edition, engineEdition, instance) = (r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3));
        }

        var list = new List<DatabaseReport>();
        await using (var cmd = new SqlCommand(DatabasesSql, conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
                list.Add(new DatabaseReport(instance, version, edition, engineEdition, r.GetString(0), r.GetString(1), r.GetString(2),
                    r.GetInt64(3), r.GetInt64(4), r.IsDBNull(5) ? null : r.GetInt64(5), r.GetInt32(6),
                    r.GetBoolean(7), r.GetBoolean(8), r.IsDBNull(9) ? null : r.GetString(9), r.GetInt32(10), r.GetInt32(11)));
        }
        return list;
    }
}
