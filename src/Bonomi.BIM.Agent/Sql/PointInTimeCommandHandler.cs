using System.Text.Json;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Sql;

/// <summary>
/// Restauração a ponto no tempo em banco novo (RF074, SDD §20.3). Payload:
/// {"database","targetDatabase","stopAtUtc","files":[{"fileName","type"}]} com o plano calculado pelo BIM.
/// </summary>
public sealed class PointInTimeCommandHandler(Func<PointInTimeRequest, CancellationToken, Task<PointInTimeReport>> run) : IAgentCommandHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string CommandType => "PointInTimeRestore";

    public async Task<AgentCommandResult> ExecuteAsync(AgentCommandEnvelope command, CancellationToken ct)
    {
        PointInTimeRequest? request;
        try { request = JsonSerializer.Deserialize<PointInTimeRequest>(command.Payload, Json); }
        catch (JsonException) { return AgentCommandResult.Failure(command.Id, "Payload inválido."); }
        if (request is null || string.IsNullOrWhiteSpace(request.Database) || request.Files is null)
            return AgentCommandResult.Failure(command.Id, "Payload inválido.");
        if (PointInTimeRestorer.Validate(request) is { } invalid) return AgentCommandResult.Failure(command.Id, invalid);

        var report = await run(request, ct);
        var summary = JsonSerializer.Serialize(new
        {
            report.TargetDatabase, report.FilesRestored, report.StopAtUtc, report.CheckDb, report.Rows, report.DurationMs,
        }, Json);
        return report.Succeeded
            ? AgentCommandResult.Success(command.Id, summary)
            : AgentCommandResult.Failure(command.Id, report.Error is { Length: > 1000 } e ? e[..1000] : report.Error ?? "Falha na restauração.");
    }
}
