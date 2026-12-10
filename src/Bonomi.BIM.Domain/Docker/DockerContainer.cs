using System.Text.RegularExpressions;
using Bonomi.BIM.Domain.Agents;

namespace Bonomi.BIM.Domain.Docker;

public enum ContainerState { Unknown, Created, Running, Paused, Restarting, Exited, Dead, Removing }

public static class ContainerStates
{
    public static ContainerState Parse(string? raw)
        => Enum.TryParse<ContainerState>(raw, ignoreCase: true, out var s) && Enum.IsDefined(s) && !int.TryParse(raw, out _)
            ? s
            : ContainerState.Unknown;

    public static bool IsStopped(this ContainerState s) => s is ContainerState.Exited or ContainerState.Created or ContainerState.Dead;
}

/// <summary>Container como o agente o viu (RF035, RF036, RF037, RF040).</summary>
public sealed record ContainerSnapshot(
    string ContainerId, string Name, string Image, string? State, string? Status,
    DateTimeOffset? StartedAt, double? CpuPercent, long? MemoryBytes);

/// <summary>Container de um servidor, identificado internamente por um Guid estável entre relatórios.</summary>
public sealed partial class DockerContainer
{
    public const int MaxNameLength = 200;
    public const int MaxImageLength = 300;
    public const int MaxStatusLength = 200;

    private DockerContainer() { }

    public Guid Id { get; private set; }
    public Guid ServerId { get; private set; }
    public string ContainerId { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Image { get; private set; } = "";
    public ContainerState State { get; private set; }
    public string? StatusText { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public double? CpuPercent { get; private set; }
    public long? MemoryBytes { get; private set; }
    public DateTimeOffset ReportedAt { get; private set; }

    public string ShortId => ContainerId[..12];

    internal static DockerContainer From(Guid serverId, string normalizedId, ContainerSnapshot s, DateTimeOffset now)
    {
        var c = new DockerContainer { Id = Guid.CreateVersion7(now), ServerId = serverId, ContainerId = normalizedId };
        c.Apply(s, now);
        return c;
    }

    internal void Apply(ContainerSnapshot s, DateTimeOffset now)
    {
        Name = Truncate((s.Name ?? "").TrimStart('/'), MaxNameLength);
        Image = Truncate(s.Image ?? "", MaxImageLength);
        State = ContainerStates.Parse(s.State);
        StatusText = s.Status is null ? null : Truncate(s.Status, MaxStatusLength);
        StartedAt = s.StartedAt;
        CpuPercent = s.CpuPercent is { } cpu && double.IsFinite(cpu) && cpu >= 0 ? cpu : null;
        MemoryBytes = s.MemoryBytes is >= 0 ? s.MemoryBytes : null;
        ReportedAt = now;
    }

    /// <summary>Id de container Docker: hexadecimal, 12 a 64 caracteres. Normaliza para minúsculas.</summary>
    public static string NormalizeId(string? id)
    {
        var v = (id ?? "").Trim().ToLowerInvariant();
        if (!HexId().IsMatch(v)) throw new DomainException("Identificador de container inválido.");
        return v;
    }

    public static bool IsValidId(string? id) => HexId().IsMatch((id ?? "").Trim().ToLowerInvariant());

    private static string Truncate(string v, int max) => v.Length <= max ? v : v[..max];

    [GeneratedRegex("^[0-9a-f]{12,64}$")]
    private static partial Regex HexId();
}

public sealed record InventoryChange(IReadOnlyList<DockerContainer> Added, IReadOnlyList<DockerContainer> Removed);

/// <summary>Reconciliação do inventário de um servidor com o relatório do agente (SDD §13.2).</summary>
public static class DockerInventory
{
    public const int MaxContainersPerServer = 500;

    public static InventoryChange Reconcile(Guid serverId, IReadOnlyList<DockerContainer> current, IReadOnlyList<ContainerSnapshot> reported, DateTimeOffset now)
    {
        if (reported.Count > MaxContainersPerServer)
            throw new DomainException($"Inventário acima do limite de {MaxContainersPerServer} containers.");

        var byId = new Dictionary<string, ContainerSnapshot>(StringComparer.Ordinal);
        foreach (var s in reported) byId.TryAdd(DockerContainer.NormalizeId(s.ContainerId), s);

        var known = current.ToDictionary(c => c.ContainerId, StringComparer.Ordinal);
        var added = new List<DockerContainer>();
        foreach (var (id, snapshot) in byId)
        {
            if (known.TryGetValue(id, out var existing)) existing.Apply(snapshot, now);
            else added.Add(DockerContainer.From(serverId, id, snapshot, now));
        }
        var removed = current.Where(c => !byId.ContainsKey(c.ContainerId)).ToList();
        return new InventoryChange(added, removed);
    }
}

public enum ContainerAction { Start, Stop, Restart, Remove }

/// <summary>Estados de origem permitidos para cada ação (SDD §13.3).</summary>
public static class ContainerActionRules
{
    public static bool IsAllowed(ContainerAction action, ContainerState state) => action switch
    {
        ContainerAction.Start => state is ContainerState.Created or ContainerState.Exited,
        ContainerAction.Stop => state is ContainerState.Running or ContainerState.Paused or ContainerState.Restarting,
        ContainerAction.Restart => state is ContainerState.Running or ContainerState.Paused or ContainerState.Exited or ContainerState.Created,
        // Só parado (SDD §21.6): o Docker recusa remover um container rodando sem force, e o BIM nunca usa force.
        ContainerAction.Remove => state is ContainerState.Exited or ContainerState.Created or ContainerState.Dead,
        _ => false
    };

    public static AgentCommandType ToCommandType(this ContainerAction action) => action switch
    {
        ContainerAction.Start => AgentCommandType.StartContainer,
        ContainerAction.Stop => AgentCommandType.StopContainer,
        ContainerAction.Restart => AgentCommandType.RestartContainer,
        ContainerAction.Remove => AgentCommandType.RemoveContainer,
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    public static string AuditAction(this ContainerAction action) => $"docker.container.{action.ToString().ToLowerInvariant()}";

    public static ContainerAction? FromCommandType(AgentCommandType type) => type switch
    {
        AgentCommandType.StartContainer => ContainerAction.Start,
        AgentCommandType.StopContainer => ContainerAction.Stop,
        AgentCommandType.RestartContainer => ContainerAction.Restart,
        AgentCommandType.RemoveContainer => ContainerAction.Remove,
        _ => null
    };
}
