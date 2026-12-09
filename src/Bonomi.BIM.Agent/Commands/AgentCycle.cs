using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Agent.Docker;

namespace Bonomi.BIM.Agent.Commands;

/// <summary>
/// Executado após cada heartbeat (SDD §13.1, §14.3): busca os comandos pendentes quando o heartbeat indica algum,
/// executa cada um em segundo plano e envia o resultado, e manda o inventário Docker no intervalo ou após uma ação Docker.
/// Comandos rápidos terminam dentro do mesmo ciclo; os longos (backup completo) seguem sem bloquear o heartbeat.
/// </summary>
public sealed class AgentCycle(
    IDockerEngine? docker, CommandDispatcher dispatcher, Func<DateTimeOffset> clock, TimeSpan inventoryInterval, TimeSpan? waitForCommands = null)
{
    private static readonly HashSet<string> DockerCommands = new(StringComparer.Ordinal) { "StartContainer", "StopContainer", "RestartContainer" };
    private readonly TimeSpan _wait = waitForCommands ?? TimeSpan.FromSeconds(5);
    private readonly List<Task> _running = new();
    private DateTimeOffset? _lastInventory;
    private volatile bool _dockerChanged;

    public async Task RunOnceAsync(IAgentGateway gateway, int pendingCommands, CancellationToken ct)
    {
        _running.RemoveAll(t => t.IsCompleted);
        if (pendingCommands > 0)
        {
            foreach (var command in await gateway.PullCommandsAsync(10, ct))
                _running.Add(Task.Run(async () =>
                {
                    var result = await dispatcher.DispatchAsync(command, ct);
                    await gateway.ReportCommandResultAsync(result, ct);
                    if (DockerCommands.Contains(command.Type)) _dockerChanged = true;
                }, ct));
            if (_running.Count > 0) await Task.WhenAny(Task.WhenAll(_running), Task.Delay(_wait, ct));
        }

        if (docker is null) return;
        var now = clock();
        if (_dockerChanged || _lastInventory is null || now - _lastInventory >= inventoryInterval)
        {
            _dockerChanged = false;
            await gateway.ReportInventoryAsync(await docker.ListContainersAsync(ct), ct);
            _lastInventory = now;
        }
    }
}
