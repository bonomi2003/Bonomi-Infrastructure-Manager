using System.Text.Json;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Sql;

/// <summary>Teste de restauração em banco isolado (CT019, SDD §18.4). Payload: {"database": "..."}.</summary>
public sealed class RestoreTestCommandHandler(Func<string, CancellationToken, Task<RestoreTestReport>> run) : IAgentCommandHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string CommandType => "RestoreTest";

    public async Task<AgentCommandResult> ExecuteAsync(AgentCommandEnvelope command, CancellationToken ct)
    {
        string? database;
        try
        {
            using var doc = JsonDocument.Parse(command.Payload);
            database = doc.RootElement.TryGetProperty("database", out var d) ? d.GetString() : null;
        }
        catch (JsonException) { return AgentCommandResult.Failure(command.Id, "Payload inválido."); }
        if (string.IsNullOrWhiteSpace(database) || database.Length > 128) return AgentCommandResult.Failure(command.Id, "Banco não informado.");

        var report = await run(database, ct);
        var summary = JsonSerializer.Serialize(new
        {
            report.FullFile, report.LogsApplied, report.RecoveryPoint, report.CheckDb, report.Rows, report.DurationMs,
        }, Json);
        return report.Succeeded
            ? AgentCommandResult.Success(command.Id, summary)
            : AgentCommandResult.Failure(command.Id, Truncate(report.Error ?? "Falha no teste de restauração.", 1000));
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
