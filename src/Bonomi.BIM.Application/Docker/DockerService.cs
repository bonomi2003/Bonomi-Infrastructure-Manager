using System.Text.Json;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Agents;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Docker;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Docker;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.Application.Docker;

public interface IDockerRepository
{
    Task<IReadOnlyList<DockerContainer>> ListAsync(Guid? serverId, CancellationToken ct);
    Task<DockerContainer?> GetAsync(Guid id, CancellationToken ct);
    Task AddRangeAsync(IEnumerable<DockerContainer> containers, CancellationToken ct);
    void RemoveRange(IEnumerable<DockerContainer> containers);
}

/// <summary>Inventário e ações Docker (MOD-04, SDD §13). A unidade de trabalho é a do IServerRepository.</summary>
public sealed class DockerService(
    IServerRepository servers, IDockerRepository docker, IAgentCommandRepository commands, IAuditLog audit, IClock clock,
    IRealtimeNotifier? notifier = null)
{
    public static readonly TimeSpan CommandTtl = TimeSpan.FromMinutes(5);
    public const int MaxPull = 20;
    private readonly IRealtimeNotifier _notifier = notifier ?? NullRealtimeNotifier.Instance;

    public async Task<int> ReportInventoryAsync(Guid agentId, string thumbprint, IReadOnlyList<ContainerReport> reported, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var server = await servers.AuthenticateCertificateAsync(agentId, thumbprint, now, ct);
        var current = await docker.ListAsync(server.Id, ct);
        var change = DockerInventory.Reconcile(server.Id, current,
            reported.Select(r => new ContainerSnapshot(r.ContainerId, r.Name, r.Image, r.State, r.Status, r.StartedAt, r.CpuPercent, r.MemoryBytes,
                r.Details is { } d ? new ContainerDetails(d.RestartCount, d.RestartPolicy, d.ComposeProject, d.ComposeService, d.Ports, d.Networks,
                    d.Mounts, d.CpuLimit, d.MemoryLimitBytes) : null)).ToList(),
            now);
        await docker.AddRangeAsync(change.Added, ct);
        docker.RemoveRange(change.Removed);
        await servers.SaveChangesAsync(ct);
        await _notifier.ContainersChangedAsync(server.Id, ct);
        return current.Count + change.Added.Count - change.Removed.Count;
    }

    public async Task<IReadOnlyList<ContainerDto>> ListContainersAsync(Guid? serverId, CancellationToken ct)
    {
        var list = await docker.ListAsync(serverId, ct);
        var names = new Dictionary<Guid, string>();
        var result = new List<ContainerDto>(list.Count);
        foreach (var c in list)
        {
            if (!names.TryGetValue(c.ServerId, out var name))
                names[c.ServerId] = name = (await servers.GetAsync(c.ServerId, ct))?.Name ?? "";
            result.Add(ToDto(c, name));
        }
        return result.OrderBy(c => c.ServerName).ThenBy(c => c.Name).ToList();
    }

    public async Task<ContainerDto?> GetContainerAsync(Guid id, CancellationToken ct)
    {
        var c = await docker.GetAsync(id, ct);
        return c is null ? null : ToDto(c, (await servers.GetAsync(c.ServerId, ct))?.Name ?? "");
    }

    public async Task<(int Running, int Stopped)> CountContainersAsync(CancellationToken ct)
    {
        var all = await docker.ListAsync(null, ct);
        return (all.Count(c => c.State == ContainerState.Running), all.Count(c => c.State.IsStopped()));
    }

    public async Task<OperationAcceptedDto> RequestActionAsync(Guid containerId, ContainerAction action, string? idempotencyKey, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var container = await docker.GetAsync(containerId, ct) ?? throw new NotFoundException("Container não encontrado.");
        var (server, agent) = await AgentForAsync(container.ServerId, ct);

        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.CreateVersion7(now).ToString() : idempotencyKey.Trim();
        if (key.Length > 100) throw new DomainException("Idempotency-Key deve ter até 100 caracteres.");
        if (await commands.FindByIdempotencyKeyAsync(agent.Id, key, ct) is { } existing)
            return Accepted(existing);

        if (!ContainerActionRules.IsAllowed(action, container.State))
            throw new ConflictException($"Não é possível executar {action} com o container em {container.State}.");

        var command = await QueueAsync(server, agent, container, action.ToCommandType(), new { containerId = container.ContainerId },
            action.AuditAction(), "", actor, now, ct, key);
        await servers.SaveChangesAsync(ct);
        await _notifier.OperationChangedAsync(ToDto(command, server.Id), ct);
        return Accepted(command);
    }

    public const int MaxLogLines = 2000;
    public const int MaxLogMinutes = 7 * 24 * 60;

    /// <summary>Logs sob demanda (SDD §24, D20/D21): só o pedido vai para a auditoria, nunca o conteúdo.</summary>
    public async Task<OperationAcceptedDto> RequestLogsAsync(Guid containerId, ContainerLogsRequest req, Actor actor, CancellationToken ct)
    {
        if (req.Tail is < 1 or > MaxLogLines) throw new DomainException($"Linhas devem ficar entre 1 e {MaxLogLines}.");
        if (req.SinceMinutes is < 1 or > MaxLogMinutes) throw new DomainException("Período deve ficar entre 1 minuto e 7 dias.");
        var now = clock.UtcNow;
        var container = await docker.GetAsync(containerId, ct) ?? throw new NotFoundException("Container não encontrado.");
        var (server, agent) = await AgentForAsync(container.ServerId, ct);
        var command = await QueueAsync(server, agent, container, AgentCommandType.ContainerLogs,
            new { containerId = container.ContainerId, tail = req.Tail, sinceMinutes = req.SinceMinutes },
            "docker.container.logs", $"linhas={req.Tail}{(req.SinceMinutes is { } m ? $" minutos={m}" : "")} ", actor, now, ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.OperationChangedAsync(ToDto(command, server.Id), ct);
        return Accepted(command);
    }

    /// <summary>Volumes e redes do Docker do servidor (SDD §24, D24), lidos na hora pelo agente.</summary>
    public async Task<OperationAcceptedDto> RequestResourcesAsync(Guid serverId, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var (server, agent) = await AgentForAsync(serverId, ct);
        var command = AgentCommand.Create(agent.Id, AgentCommandType.ListDockerResources, "{}", Guid.CreateVersion7(now).ToString(),
            Guid.CreateVersion7(now), now, CommandTtl, requestedByName: actor.Name, target: "docker/resources");
        await commands.AddAsync(command, ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.OperationChangedAsync(ToDto(command, server.Id), ct);
        return Accepted(command);
    }

    /// <summary>Limites e política de reinício (SDD §24, D26), auditado com antes e depois.</summary>
    public async Task<OperationAcceptedDto> RequestSettingsAsync(Guid containerId, ContainerSettingsRequest req, Actor actor, CancellationToken ct)
    {
        var settings = ContainerSettings.Create(req.Cpus, req.MemoryMb, req.RestartPolicy);
        var now = clock.UtcNow;
        var container = await docker.GetAsync(containerId, ct) ?? throw new NotFoundException("Container não encontrado.");
        var (server, agent) = await AgentForAsync(container.ServerId, ct);
        var before = new ContainerSettings(container.CpuLimit, container.MemoryLimitBytes, container.RestartPolicy, 0).Describe();
        var command = await QueueAsync(server, agent, container, AgentCommandType.UpdateContainer,
            new { containerId = container.ContainerId, cpus = settings.Cpus, memoryBytes = settings.MemoryBytes, restartPolicy = settings.RestartPolicy,
                maxRetries = settings.MaxRetries },
            "docker.container.update", $"antes: {(before.Length == 0 ? "sem limites" : before)}; depois: {settings.Describe()} ", actor, now, ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.OperationChangedAsync(ToDto(command, server.Id), ct);
        return Accepted(command);
    }

    public async Task<IReadOnlyList<DockerStackDto>> ListStacksAsync(Guid? serverId, CancellationToken ct)
    {
        var list = new List<DockerStackDto>();
        var names = new Dictionary<Guid, string>();
        foreach (var stack in DockerStacks.Group(await docker.ListAsync(serverId, ct)))
        {
            if (!names.TryGetValue(stack.ServerId, out var name))
                names[stack.ServerId] = name = (await servers.GetAsync(stack.ServerId, ct))?.Name ?? "";
            list.Add(new DockerStackDto(stack.ServerId, name, stack.Project, stack.State, stack.Containers.Select(c => ToDto(c, name)).ToList()));
        }
        return list.OrderBy(s => s.ServerName).ThenBy(s => s.Project).ToList();
    }

    /// <summary>Ação na stack (SDD §24, D25): um comando por container elegível, numa só entrada de auditoria.</summary>
    public async Task<IReadOnlyList<OperationAcceptedDto>> RequestStackActionAsync(Guid serverId, string project, ContainerAction action, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var stack = DockerStacks.Group(await docker.ListAsync(serverId, ct)).FirstOrDefault(s => s.Project == project)
            ?? throw new NotFoundException("Stack não encontrada neste servidor.");
        var targets = DockerStacks.Eligible(stack, action);
        if (targets.Count == 0) throw new ConflictException($"Nenhum container da stack {project} pode receber {action} agora.");
        var (server, agent) = await AgentForAsync(serverId, ct);
        var created = new List<AgentCommand>();
        foreach (var c in targets)
        {
            var command = AgentCommand.Create(agent.Id, action.ToCommandType(), JsonSerializer.Serialize(new { containerId = c.ContainerId }),
                Guid.CreateVersion7(now).ToString(), Guid.CreateVersion7(now), now, CommandTtl, requestedByName: actor.Name, target: $"container/{c.Name}");
            await commands.AddAsync(command, ct);
            created.Add(command);
        }
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, $"docker.stack.{action.ToString().ToLowerInvariant()}",
            $"server/{server.Id}/stack/{project}", "Requested",
            $"containers={string.Join(',', targets.Select(t => t.Name))} operations={string.Join(',', created.Select(c => c.Id))}", now), ct);
        await servers.SaveChangesAsync(ct);
        foreach (var c in created) await _notifier.OperationChangedAsync(ToDto(c, server.Id), ct);
        return created.Select(Accepted).ToList();
    }

    private async Task<(Domain.Servers.Server Server, ServerAgent Agent)> AgentForAsync(Guid serverId, CancellationToken ct)
    {
        var server = await servers.GetAsync(serverId, ct) ?? throw new NotFoundException("Servidor não encontrado.");
        if (server.Agent is not { IsRevoked: false, CertificateThumbprint: not null } agent)
            throw new ConflictException("O agente deste servidor não está apto a receber comandos.");
        return (server, agent);
    }

    private async Task<AgentCommand> QueueAsync(Domain.Servers.Server server, ServerAgent agent, DockerContainer container, AgentCommandType type,
        object payload, string auditAction, string detail, Actor actor, DateTimeOffset now, CancellationToken ct, string? key = null)
    {
        var command = AgentCommand.Create(agent.Id, type, JsonSerializer.Serialize(payload, PayloadJson), key ?? Guid.CreateVersion7(now).ToString(),
            Guid.CreateVersion7(now), now, CommandTtl, requestedByName: actor.Name, target: $"container/{container.Name}");
        await commands.AddAsync(command, ct);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, auditAction, $"server/{server.Id}/container/{container.Name}",
            "Requested", $"{detail}operation={command.Id}", now), ct);
        return command;
    }

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<AgentCommandEnvelope>> PullCommandsAsync(Guid agentId, string thumbprint, int max, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var server = await servers.AuthenticateCertificateAsync(agentId, thumbprint, now, ct);
        var pending = await commands.ListPendingAsync(agentId, Math.Clamp(max, 1, MaxPull), ct);
        var delivered = new List<AgentCommand>();
        var changed = new List<AgentCommand>();
        foreach (var c in pending)
        {
            try
            {
                c.MarkDispatched(now);
                delivered.Add(c);
            }
            catch (DomainException) { /* expirado: MarkDispatched já marcou como Expired */ }
            changed.Add(c);
        }
        if (changed.Count == 0) return [];
        await servers.SaveChangesAsync(ct);
        foreach (var c in changed) await _notifier.OperationChangedAsync(ToDto(c, server.Id), ct);
        return delivered.Select(c => new AgentCommandEnvelope(c.Id, c.CommandType.ToString(), c.Payload, c.IdempotencyKey, c.ExpiresAt)).ToList();
    }

    public async Task ReportCommandResultAsync(Guid agentId, string thumbprint, AgentCommandResult result, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var server = await servers.AuthenticateCertificateAsync(agentId, thumbprint, now, ct);
        var command = await commands.GetAsync(result.CommandId, ct);
        if (command is null || command.AgentId != agentId) throw new UnauthorizedAgentException();
        if (command.IsFinished) return; // resultado repetido: idempotente

        if (command.Status == AgentCommandStatus.Dispatched) command.MarkRunning(now);
        // A árvore de pastas é o único resultado grande (SDD §21.5).
        var max = command.CommandType is AgentCommandType.BrowseFolders or AgentCommandType.SqlDiagnostics or AgentCommandType.ContainerLogs
            or AgentCommandType.ListDockerResources ? MaxLargeResult : 1000;
        if (result.Succeeded) command.Complete(Limit(result.Result, max) ?? "", now);
        else command.Fail(Limit(result.Error) ?? "Falha sem detalhes.", now);

        var action = ContainerActionRules.FromCommandType(command.CommandType);
        await audit.RecordAsync(new AuditRecord($"agent/{agentId}", "mtls",
            action?.AuditAction() ?? AuditActionFor(command.CommandType), $"server/{server.Id}/{command.Target}",
            result.Succeeded ? "Success" : "Failed", $"operation={command.Id}{(result.Succeeded ? "" : $" erro={Limit(result.Error)}")}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.OperationChangedAsync(ToDto(command, server.Id), ct);
    }

    public async Task<OperationDto?> GetOperationAsync(Guid id, CancellationToken ct)
    {
        var c = await commands.GetAsync(id, ct);
        return c is null ? null : ToDto(c, (await servers.GetByAgentIdAsync(c.AgentId, ct))?.Id);
    }

    public async Task<IReadOnlyList<OperationDto>> ListOperationsAsync(Guid? serverId, int take, CancellationToken ct)
    {
        take = Math.Clamp(take, 1, 200);
        if (serverId is { } id)
        {
            var server = await servers.GetAsync(id, ct);
            if (server?.Agent is null) return [];
            return (await commands.ListRecentAsync(server.Agent.Id, take, ct)).Select(c => ToDto(c, id)).ToList();
        }
        var list = new List<OperationDto>();
        foreach (var c in await commands.ListRecentAsync(null, take, ct))
            list.Add(ToDto(c, (await servers.GetByAgentIdAsync(c.AgentId, ct))?.Id));
        return list;
    }

    public const int MaxLargeResult = 60_000;

    private static string AuditActionFor(AgentCommandType type) => type switch
    {
        AgentCommandType.SqlDiagnostics => "database.diagnostics",
        AgentCommandType.SetDatabaseOption => "database.options.fix",
        AgentCommandType.CreateDatabase => "database.create",
        AgentCommandType.ContainerLogs => "docker.container.logs",
        AgentCommandType.UpdateContainer => "docker.container.update",
        AgentCommandType.ListDockerResources => "docker.resources.list",
        _ => $"agent.command.{type}"
    };

    private static string? Limit(string? v, int max = 1000) => v is null ? null : v.Length <= max ? v : v[..max];

    private static OperationAcceptedDto Accepted(AgentCommand c)
        => new(c.Id, c.Status.ToString(), c.CommandType.ToString(), "Operação encaminhada para execução.");

    private static OperationDto ToDto(AgentCommand c, Guid? serverId) => new(
        c.Id, serverId, c.CommandType.ToString(), c.Status.ToString(), c.Target, c.RequestedByName, c.CreatedAt, c.FinishedAt, c.Result, c.ErrorMessage);

    private static ContainerDto ToDto(DockerContainer c, string serverName) => new(
        c.Id, c.ServerId, serverName, c.ShortId, c.Name, c.Image, c.State.ToString(), c.StatusText, c.StartedAt, c.CpuPercent, c.MemoryBytes, c.ReportedAt,
        c.RestartCount, c.RestartsInWindow, c.IsRestartLooping, c.RestartPolicy, c.ComposeProject, c.ComposeService, c.Ports, c.Networks, c.Mounts,
        c.CpuLimit, c.MemoryLimitBytes);
}
