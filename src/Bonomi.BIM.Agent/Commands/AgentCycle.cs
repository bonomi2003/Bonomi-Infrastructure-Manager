using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Agent.Docker;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Commands;

/// <summary>
/// Executado após cada heartbeat (SDD §13.1, §14.3): busca os comandos pendentes quando o heartbeat indica algum,
/// executa cada um em segundo plano e envia o resultado, e manda o inventário Docker no intervalo ou após uma ação Docker.
/// Comandos rápidos terminam dentro do mesmo ciclo; os longos (backup completo) seguem sem bloquear o heartbeat.
/// </summary>
/// <remarks>
/// SDD §33 (D67): o inventário Docker tem tempo limite e, se falhar, só é tentado de novo depois de uma pausa. Um Docker
/// que não responde (Docker Desktop sem sessão no Windows Server) não pode segurar o ciclo nem o heartbeat seguinte.
/// </remarks>
public sealed class AgentCycle(
    IDockerEngine? docker, CommandDispatcher dispatcher, Func<DateTimeOffset> clock, TimeSpan inventoryInterval, TimeSpan? waitForCommands = null,
    TimeSpan? dockerTimeout = null, TimeSpan? dockerBackoff = null, Action<string>? log = null)
{
    private readonly TimeSpan _dockerTimeout = dockerTimeout ?? TimeSpan.FromSeconds(45);
    private readonly TimeSpan _dockerBackoff = dockerBackoff ?? TimeSpan.FromMinutes(5);
    private DateTimeOffset? _dockerRetryAt;
    private string? _lastDockerError;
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
        if (_dockerRetryAt is { } retry && now < retry) return;
        if (_dockerChanged || _lastInventory is null || now - _lastInventory >= inventoryInterval)
        {
            _dockerChanged = false;
            IReadOnlyList<ContainerReport> containers;
            try
            {
                // WaitAsync abandona a chamada mesmo se o pipe ignorar o cancelamento.
                containers = await docker.ListContainersAsync(ct).WaitAsync(_dockerTimeout, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var error = ex is TimeoutException ? $"Docker não respondeu em {_dockerTimeout.TotalSeconds:0} s" : $"Docker indisponível: {ex.Message}";
                if (error != _lastDockerError)
                    log?.Invoke($"{error}. Inventário Docker suspenso por {_dockerBackoff.TotalMinutes:0} min; heartbeat, SQL e backups seguem.");
                _lastDockerError = error;
                _dockerRetryAt = now + _dockerBackoff;
                return;
            }
            _dockerRetryAt = null;
            if (_lastDockerError is not null) { log?.Invoke("Docker voltou a responder; inventário retomado."); _lastDockerError = null; }
            await gateway.ReportInventoryAsync(containers, ct);
            _lastInventory = now;
        }
    }
}
