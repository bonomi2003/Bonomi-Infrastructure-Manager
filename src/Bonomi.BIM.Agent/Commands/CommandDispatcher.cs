using System.Collections.Concurrent;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Commands;

/// <summary>Contrato de execução (seção 14.2).</summary>
public interface IAgentCommandHandler
{
    string CommandType { get; }
    Task<AgentCommandResult> ExecuteAsync(AgentCommandEnvelope command, CancellationToken ct);
}

/// <summary>
/// Distribui comandos para handlers registrados. Tipos desconhecidos são recusados (RNF023),
/// comandos expirados não executam e a mesma IdempotencyKey executa uma única vez (CT021).
/// </summary>
public sealed class CommandDispatcher(IEnumerable<IAgentCommandHandler> handlers, Func<DateTimeOffset> clock)
{
    private readonly Dictionary<string, IAgentCommandHandler> _handlers = handlers.ToDictionary(h => h.CommandType, StringComparer.Ordinal);
    // A mesma chave entregue duas vezes, mesmo em paralelo, executa uma única vez.
    private readonly ConcurrentDictionary<string, Lazy<Task<AgentCommandResult>>> _executed = new(StringComparer.Ordinal);

    public Task<AgentCommandResult> DispatchAsync(AgentCommandEnvelope command, CancellationToken ct)
    {
        if (!_handlers.TryGetValue(command.Type, out var handler))
            return Task.FromResult(AgentCommandResult.Failure(command.Id, $"Tipo de comando não suportado: {command.Type}"));
        if (clock() > command.ExpiresAt && !_executed.ContainsKey(command.IdempotencyKey))
            return Task.FromResult(AgentCommandResult.Failure(command.Id, "Comando expirado."));

        return _executed.GetOrAdd(command.IdempotencyKey,
            _ => new Lazy<Task<AgentCommandResult>>(() => handler.ExecuteAsync(command, ct))).Value;
    }
}
