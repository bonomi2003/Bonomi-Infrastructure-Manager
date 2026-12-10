using System.Text.Json;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Failover;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.Sql;

/// <summary>Comandos do failover (SDD §16.4): FenceServer, RestoreLog, PromoteReplica, ValidatePrimary e RebuildReplica.</summary>
public sealed class FailoverCommandHandler(string commandType, Func<FailoverActions, string, CancellationToken, Task<string>> run, FailoverActions actions)
    : IAgentCommandHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string CommandType => commandType;

    public static IEnumerable<IAgentCommandHandler> All(FailoverActions actions) =>
    [
        new FailoverCommandHandler("FenceServer", async (a, p, ct) => Serialize(await a.FenceAsync(Parse<FenceCommandPayload>(p), ct)), actions),
        new FailoverCommandHandler("RestoreLog", async (a, p, ct) => Serialize(await a.ApplyAsync(Parse<ApplyLogsPayload>(p), ct)), actions),
        new FailoverCommandHandler("PromoteReplica", (a, p, ct) => a.PromoteAsync(Parse<DatabasesPayload>(p), ct), actions),
        new FailoverCommandHandler("ValidatePrimary", (a, p, ct) => a.ValidateAsync(Parse<DatabasesPayload>(p), ct), actions),
        new FailoverCommandHandler("RebuildReplica", (a, p, ct) => a.PreserveAndDropAsync(Parse<DatabasesPayload>(p), ct), actions),
    ];

    public async Task<AgentCommandResult> ExecuteAsync(AgentCommandEnvelope command, CancellationToken ct)
    {
        try
        {
            return AgentCommandResult.Success(command.Id, await run(actions, command.Payload, ct));
        }
        catch (Exception ex) when (ex is FailoverActionException or JsonException or SqlException or IOException or InvalidOperationException)
        {
            return AgentCommandResult.Failure(command.Id, ex is JsonException ? "Payload inválido." : ex.Message);
        }
    }

    private static T Parse<T>(string payload) where T : class
        => JsonSerializer.Deserialize<T>(payload, Json) ?? throw new JsonException("vazio");

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
}
