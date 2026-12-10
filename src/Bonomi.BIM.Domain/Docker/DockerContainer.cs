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
    DateTimeOffset? StartedAt, double? CpuPercent, long? MemoryBytes, ContainerDetails? Details = null);

/// <summary>Detalhes do <c>inspect</c> (SDD §24, D22). Agentes antigos não mandam.</summary>
public sealed record ContainerDetails(
    int? RestartCount, string? RestartPolicy, string? ComposeProject, string? ComposeService,
    string? Ports, string? Networks, string? Mounts, double? CpuLimit, long? MemoryLimitBytes);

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
    public int? RestartCount { get; private set; }
    public string? RestartPolicy { get; private set; }
    public string? ComposeProject { get; private set; }
    public string? ComposeService { get; private set; }
    public string? Ports { get; private set; }
    public string? Networks { get; private set; }
    public string? Mounts { get; private set; }
    public double? CpuLimit { get; private set; }
    public long? MemoryLimitBytes { get; private set; }
    public DateTimeOffset? RestartWindowStartedAt { get; private set; }
    public int? RestartCountAtWindowStart { get; private set; }

    public const int MaxDetailLength = 1000;
    /// <summary>Janela fixa de contagem de reinícios (D23).</summary>
    public static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(10);
    public const int RestartLoopThreshold = 3;

    public int RestartsInWindow => RestartCount is { } rc && RestartCountAtWindowStart is { } start ? Math.Max(0, rc - start) : 0;
    public bool IsRestartLooping => State == ContainerState.Restarting || RestartsInWindow >= RestartLoopThreshold;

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
        var d = s.Details;
        RestartPolicy = Clip(d?.RestartPolicy, 50);
        ComposeProject = Clip(d?.ComposeProject, MaxNameLength);
        ComposeService = Clip(d?.ComposeService, MaxNameLength);
        Ports = Clip(d?.Ports, MaxDetailLength);
        Networks = Clip(d?.Networks, MaxDetailLength);
        Mounts = Clip(d?.Mounts, MaxDetailLength);
        CpuLimit = d?.CpuLimit is { } cpu2 && double.IsFinite(cpu2) && cpu2 > 0 ? cpu2 : null;
        MemoryLimitBytes = d?.MemoryLimitBytes is > 0 ? d.MemoryLimitBytes : null;
        RestartCount = d?.RestartCount is >= 0 ? d.RestartCount : null;
        if (RestartCount is not { } rc) { RestartWindowStartedAt = null; RestartCountAtWindowStart = null; }
        else if (RestartWindowStartedAt is not { } started || now - started >= RestartWindow || rc < RestartCountAtWindowStart)
        {
            // Nova janela; contador menor = container recriado.
            RestartWindowStartedAt = now;
            RestartCountAtWindowStart = rc;
        }
    }

    private static string? Clip(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null : Truncate(v.Trim(), max);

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

/// <summary>Edição de limites e política de reinício (SDD §24, D26). Vazio = manter o atual.</summary>
public sealed record ContainerSettings(double? Cpus, long? MemoryBytes, string? RestartPolicy, int MaxRetries)
{
    public const double MinCpus = 0.01, MaxCpus = 64;
    public const int MinMemoryMb = 6, MaxMemoryMb = 1024 * 1024;
    private static readonly string[] Policies = ["no", "always", "unless-stopped", "on-failure"];

    public static ContainerSettings Create(double? cpus, int? memoryMb, string? restartPolicy)
    {
        if (cpus is { } c && (!double.IsFinite(c) || c < MinCpus || c > MaxCpus))
            throw new DomainException($"CPUs devem ficar entre {MinCpus} e {MaxCpus}.");
        if (memoryMb is { } mb && (mb < MinMemoryMb || mb > MaxMemoryMb))
            throw new DomainException($"Memória deve ficar entre {MinMemoryMb} MB e 1 TB.");
        string? policy = null;
        var retries = 0;
        if (!string.IsNullOrWhiteSpace(restartPolicy))
        {
            var parts = restartPolicy.Trim().ToLowerInvariant().Split(':');
            policy = parts[0];
            if (!Policies.Contains(policy) || parts.Length > 2)
                throw new DomainException("Política de reinício deve ser no, always, unless-stopped ou on-failure[:máximo].");
            if (parts.Length == 2 && (policy != "on-failure" || !int.TryParse(parts[1], out retries) || retries is < 0 or > 1000))
                throw new DomainException("Só on-failure aceita o máximo de tentativas (0 a 1000).");
        }
        if (cpus is null && memoryMb is null && policy is null) throw new DomainException("Informe ao menos uma alteração.");
        return new ContainerSettings(cpus, memoryMb is { } m ? m * 1024L * 1024 : null, policy, retries);
    }

    public string Describe() => string.Join(" ", new[]
    {
        Cpus is { } c ? $"cpus={c.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : null,
        MemoryBytes is { } m ? $"memoria={m / (1024 * 1024)}MB" : null,
        RestartPolicy is { } p ? $"reinicio={p}{(MaxRetries > 0 ? $":{MaxRetries}" : "")}" : null
    }.Where(x => x is not null));
}

public sealed record DockerStack(Guid ServerId, string Project, IReadOnlyList<DockerContainer> Containers)
{
    /// <summary>Running = todos rodando; Stopped = nenhum; Partial = parte.</summary>
    public string State => Containers.All(c => c.State == ContainerState.Running) ? "Running"
        : Containers.Any(c => c.State == ContainerState.Running) ? "Partial" : "Stopped";
}

/// <summary>Stacks do Compose = containers com o mesmo projeto no mesmo servidor (SDD §24, D25).</summary>
public static class DockerStacks
{
    public static IReadOnlyList<DockerStack> Group(IEnumerable<DockerContainer> containers)
        => containers.Where(c => c.ComposeProject is not null)
            .GroupBy(c => (c.ServerId, c.ComposeProject!))
            .Select(g => new DockerStack(g.Key.ServerId, g.Key.Item2, g.OrderBy(c => c.Name, StringComparer.Ordinal).ToList()))
            .OrderBy(s => s.Project, StringComparer.Ordinal).ToList();

    public static IReadOnlyList<DockerContainer> Eligible(DockerStack stack, ContainerAction action)
    {
        if (action == ContainerAction.Remove) throw new DomainException("Remover a stack inteira não é permitido pelo BIM.");
        return stack.Containers.Where(c => ContainerActionRules.IsAllowed(action, c.State)).ToList();
    }
}
