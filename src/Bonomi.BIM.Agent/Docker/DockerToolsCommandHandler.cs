using System.Text.Json;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Docker;

/// <summary>
/// ContainerLogs, ListDockerResources e UpdateContainer (SDD §24). Logs e volumes/redes são leitura e funcionam com
/// <c>Agent:Docker:AllowOperations=false</c>; a edição de limites exige as operações ligadas.
/// </summary>
public sealed class DockerToolsCommandHandler(string commandType, IDockerOperations ops, bool allowOperations, Func<DateTimeOffset> clock) : IAgentCommandHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string CommandType => commandType;

    public static IEnumerable<IAgentCommandHandler> All(IDockerOperations ops, bool allowOperations, Func<DateTimeOffset> clock) =>
    [
        new DockerToolsCommandHandler("ContainerLogs", ops, allowOperations, clock),
        new DockerToolsCommandHandler("ListDockerResources", ops, allowOperations, clock),
        new DockerToolsCommandHandler("UpdateContainer", ops, allowOperations, clock),
    ];

    public async Task<AgentCommandResult> ExecuteAsync(AgentCommandEnvelope command, CancellationToken ct)
    {
        Payload? p;
        try { p = JsonSerializer.Deserialize<Payload>(command.Payload, Json); }
        catch (JsonException) { return AgentCommandResult.Failure(command.Id, "Payload inválido."); }
        if (p is null) return AgentCommandResult.Failure(command.Id, "Payload inválido.");
        if (commandType != "ListDockerResources" && !DockerEngineClient.IsValidId(p.ContainerId))
            return AgentCommandResult.Failure(command.Id, "Identificador de container inválido.");
        if (commandType == "UpdateContainer" && !allowOperations)
            return AgentCommandResult.Failure(command.Id, "Operações Docker desabilitadas neste agente (Agent:Docker:AllowOperations=false).");
        try
        {
            switch (commandType)
            {
                case "ContainerLogs":
                    return AgentCommandResult.Success(command.Id, await ops.GetLogsAsync(p.ContainerId!, p.Tail ?? 200, p.SinceMinutes, clock(), ct));
                case "ListDockerResources":
                    return AgentCommandResult.Success(command.Id, JsonSerializer.Serialize(await ops.ListResourcesAsync(ct), Json));
                default:
                    await ops.UpdateAsync(p.ContainerId!, p.Cpus, p.MemoryBytes, p.RestartPolicy, p.MaxRetries ?? 0, ct);
                    return AgentCommandResult.Success(command.Id, "limites e política de reinício atualizados");
            }
        }
        catch (Exception ex) when (ex is DockerEngineException or HttpRequestException or IOException or ArgumentException
                                       or System.Net.Sockets.SocketException or JsonException)
        {
            return AgentCommandResult.Failure(command.Id, ex.Message);
        }
    }

    private sealed record Payload(string? ContainerId, int? Tail, int? SinceMinutes, double? Cpus, long? MemoryBytes, string? RestartPolicy, int? MaxRetries);
}
