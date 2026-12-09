using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Agent.Communication;

namespace Bonomi.BIM.Agent.Docker;

/// <summary>
/// A cada ciclo de heartbeat: executa os comandos pendentes (se o heartbeat indicar algum) e envia o inventário
/// Docker no intervalo configurado ou logo após uma ação (SDD §13.1).
/// </summary>
public sealed class DockerAgentLoop(IDockerEngine engine, CommandDispatcher dispatcher, Func<DateTimeOffset> clock, TimeSpan inventoryInterval)
{
    private DateTimeOffset? _lastInventory;

    public async Task RunOnceAsync(IAgentGateway gateway, int pendingCommands, CancellationToken ct)
    {
        var executed = false;
        if (pendingCommands > 0)
        {
            foreach (var command in await gateway.PullCommandsAsync(10, ct))
            {
                var result = await dispatcher.DispatchAsync(command, ct);
                await gateway.ReportCommandResultAsync(result, ct);
                executed = true;
            }
        }

        var now = clock();
        if (executed || _lastInventory is null || now - _lastInventory >= inventoryInterval)
        {
            await gateway.ReportInventoryAsync(await engine.ListContainersAsync(ct), ct);
            _lastInventory = now;
        }
    }
}
