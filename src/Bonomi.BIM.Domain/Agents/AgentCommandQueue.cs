namespace Bonomi.BIM.Domain.Agents;

/// <summary>Fila de comandos com deduplicação por (agente, IdempotencyKey) — RNF008, CT021.</summary>
public sealed class AgentCommandQueue
{
    private readonly Dictionary<(Guid AgentId, string Key), AgentCommand> _commands = new();

    public AgentCommandQueue(IEnumerable<AgentCommand>? existing = null)
    {
        foreach (var c in existing ?? []) _commands.TryAdd((c.AgentId, c.IdempotencyKey), c);
    }

    public AgentCommand Enqueue(AgentCommand command)
    {
        var key = (command.AgentId, command.IdempotencyKey);
        if (_commands.TryGetValue(key, out var existing)) return existing;
        _commands[key] = command;
        return command;
    }

    public IReadOnlyList<AgentCommand> PendingFor(Guid agentId, DateTimeOffset now)
        => _commands.Values
            .Where(c => c.AgentId == agentId && c.Status == AgentCommandStatus.Pending && !c.IsExpired(now))
            .OrderByDescending(c => c.Priority).ThenBy(c => c.CreatedAt)
            .ToList();
}
