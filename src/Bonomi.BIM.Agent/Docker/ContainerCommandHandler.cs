using System.Text.Json;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Docker;

/// <summary>
/// Executores de StartContainer/StopContainer/RestartContainer (SDD §13.3–13.4).
/// Com <c>Agent:Docker:AllowOperations=false</c> (padrão) o comando é recusado sem tocar no Docker.
/// </summary>
public sealed class ContainerCommandHandler(string commandType, string action, IDockerEngine engine, bool allowOperations) : IAgentCommandHandler
{
    public string CommandType => commandType;

    public static IEnumerable<IAgentCommandHandler> All(IDockerEngine engine, bool allowOperations) =>
    [
        new ContainerCommandHandler("StartContainer", "start", engine, allowOperations),
        new ContainerCommandHandler("StopContainer", "stop", engine, allowOperations),
        new ContainerCommandHandler("RestartContainer", "restart", engine, allowOperations),
        new ContainerCommandHandler("RemoveContainer", "remove", engine, allowOperations),
    ];

    public async Task<AgentCommandResult> ExecuteAsync(AgentCommandEnvelope command, CancellationToken ct)
    {
        if (!allowOperations)
            return AgentCommandResult.Failure(command.Id, "Operações Docker desabilitadas neste agente (Agent:Docker:AllowOperations=false).");

        string? containerId;
        try
        {
            using var doc = JsonDocument.Parse(command.Payload);
            containerId = doc.RootElement.TryGetProperty("containerId", out var id) ? id.GetString() : null;
        }
        catch (JsonException) { return AgentCommandResult.Failure(command.Id, "Payload inválido."); }

        if (!DockerEngineClient.IsValidId(containerId))
            return AgentCommandResult.Failure(command.Id, "Identificador de container inválido.");

        try
        {
            var changed = await engine.ExecuteAsync(action, containerId!, ct);
            return AgentCommandResult.Success(command.Id, changed ? $"{action} executado" : "container já estava no estado desejado");
        }
        catch (Exception ex) when (ex is DockerEngineException or HttpRequestException or IOException or System.Net.Sockets.SocketException)
        {
            return AgentCommandResult.Failure(command.Id, ex.Message);
        }
    }
}
