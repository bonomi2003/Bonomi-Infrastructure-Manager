using System.Text.Json;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Agent.SqlServer;
using Bonomi.BIM.Contracts.Agents;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.Sql;

/// <summary>Diagnóstico, correção de opções e criação de banco (SDD §25).</summary>
public sealed class SqlToolsCommandHandler : IAgentCommandHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ISqlDatabaseTools _tools;

    private SqlToolsCommandHandler(ISqlDatabaseTools tools, string type) { _tools = tools; CommandType = type; }

    public static IReadOnlyList<IAgentCommandHandler> All(ISqlDatabaseTools tools)
        => [new SqlToolsCommandHandler(tools, "SqlDiagnostics"), new SqlToolsCommandHandler(tools, "SetDatabaseOption"), new SqlToolsCommandHandler(tools, "CreateDatabase")];

    public string CommandType { get; }

    public async Task<AgentCommandResult> ExecuteAsync(AgentCommandEnvelope command, CancellationToken ct)
    {
        JsonElement p;
        try { using var doc = JsonDocument.Parse(command.Payload); p = doc.RootElement.Clone(); }
        catch (JsonException) { return AgentCommandResult.Failure(command.Id, "Payload inválido."); }
        string? S(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        try
        {
            object result = CommandType switch
            {
                "SqlDiagnostics" => await DiagnoseAsync(S("kind"), S("orderBy"), ct),
                "SetDatabaseOption" => await FixAsync(p, S("database"), ct),
                _ => new { message = await _tools.CreateAsync(S("name") ?? "", S("recoveryModel") ?? "FULL", S("collation"), ct) },
            };
            return AgentCommandResult.Success(command.Id, JsonSerializer.Serialize(result, Json));
        }
        catch (SqlToolException ex) { return AgentCommandResult.Failure(command.Id, ex.Message); }
        catch (SqlException ex) { return AgentCommandResult.Failure(command.Id, $"SQL Server: {ex.Message}"); }
    }

    private async Task<object> DiagnoseAsync(string? kind, string? orderBy, CancellationToken ct) => kind switch
    {
        "queries" => new { kind, orderBy = orderBy ?? "cpu", queries = await _tools.QueriesAsync(orderBy ?? "cpu", ct) },
        "blocking" => new { kind, sessions = await _tools.BlockingAsync(ct) },
        "deadlocks" => new { kind, deadlocks = await _tools.DeadlocksAsync(ct) },
        _ => throw new SqlToolException("Diagnóstico inválido: use queries, blocking ou deadlocks."),
    };

    /// <summary>O agente só aplica as opções seguras; um pedido para ligar AUTO_CLOSE/AUTO_SHRINK ou trocar o PAGE_VERIFY é recusado.</summary>
    private async Task<object> FixAsync(JsonElement p, string? database, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(database)) throw new SqlToolException("Banco não informado.");
        bool Unsafe(string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        if (Unsafe("autoClose") || Unsafe("autoShrink")
            || (p.TryGetProperty("pageVerify", out var pv) && pv.ValueKind == JsonValueKind.String && pv.GetString() != "CHECKSUM"))
            throw new SqlToolException("O agente só desliga AUTO_CLOSE/AUTO_SHRINK e liga PAGE_VERIFY CHECKSUM.");
        var changes = await _tools.FixOptionsAsync(database, ct);
        return new { database, changes };
    }
}
