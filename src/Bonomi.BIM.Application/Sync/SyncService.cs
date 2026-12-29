using System.Globalization;
using System.Text.Json;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Agents;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Contracts.Docker;
using Bonomi.BIM.Contracts.Sync;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Databases;
using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.Application.Sync;

public interface ISyncRepository
{
    Task AddGroupAsync(ReplicationGroup group, CancellationToken ct);
    Task<IReadOnlyList<ReplicationGroup>> ListGroupsAsync(CancellationToken ct);
    Task<ReplicationGroup?> GetGroupAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<ReplicaState>> ListStatesAsync(Guid groupId, CancellationToken ct);
    Task AddStateAsync(ReplicaState state, CancellationToken ct);
    Task<bool> OperationExistsAsync(Guid memberId, string idempotencyKey, CancellationToken ct);
    Task AddOperationAsync(ReplicationOperation operation, CancellationToken ct);
    Task<IReadOnlyList<ReplicationOperation>> ListOperationsAsync(Guid groupId, int take, CancellationToken ct);
    Task<IReadOnlyList<QuorumVoteRecord>> ListVotesAsync(Guid groupId, CancellationToken ct);
    Task AddVoteAsync(QuorumVoteRecord vote, CancellationToken ct);
    Task<IReadOnlyList<SqlRouteState>> ListRouteStatesAsync(Guid groupId, CancellationToken ct);
    Task AddRouteStateAsync(SqlRouteState state, CancellationToken ct);
}

/// <summary>Grupos de sincronização (MOD-07, SDD §15). O BIM configura e observa; o caminho de dados é entre agentes.</summary>
public sealed class SyncService(
    IServerRepository servers, IDatabaseRepository databases, ISyncRepository sync, IAgentCommandRepository commands,
    IAuditLog audit, IClock clock, IRealtimeNotifier? notifier = null)
{
    public static readonly TimeSpan InitialBackupTtl = TimeSpan.FromHours(1);
    public const int MaxOperationsPerReport = 200;
    private readonly IRealtimeNotifier _notifier = notifier ?? NullRealtimeNotifier.Instance;

    public async Task<SyncGroupDto> CreateGroupAsync(CreateSyncGroupRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var primary = await servers.GetAsync(req.PrimaryServerId, ct) ?? throw new NotFoundException("Servidor primário não encontrado.");
        if (primary.Agent is not { IsRevoked: false, CertificateThumbprint: not null } primaryAgent)
            throw new ConflictException("O agente do primário não está apto (precisa do canal mTLS).");
        if (req.Secondaries is null || req.Secondaries.Count == 0) throw new DomainException("Informe ao menos um secundário.");

        var primaryDbs = await databases.ListAsync(primary.Id, ct);
        var names = (req.Databases ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var selected = new List<SqlDatabase>();
        foreach (var name in names)
        {
            var db = primaryDbs.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))
                     ?? throw new DomainException($"O banco '{name}' não foi reportado pelo primário.");
            if (db.RecoveryModel != RecoveryModel.Full)
                throw new DomainException($"O banco '{db.Name}' precisa do modelo de recuperação FULL (está em {db.RecoveryModel}).");
            if (!string.Equals(db.State, "ONLINE", StringComparison.OrdinalIgnoreCase))
                throw new DomainException($"O banco '{db.Name}' está {db.State}.");
            selected.Add(db);
        }
        var primaryVersion = MaxVersion(primaryDbs);

        foreach (var s in req.Secondaries)
            await CheckSecondaryAsync(s.ServerId, primaryVersion, selected.Select(d => d.Name), ct);

        var memberServers = req.Secondaries.Select(s => s.ServerId).Append(primary.Id).ToHashSet();
        foreach (var other in await sync.ListGroupsAsync(ct))
            if (other.Members.Any(m => memberServers.Contains(m.ServerId))
                && other.Databases.Intersect(selected.Select(d => d.Name), StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } clash)
                throw new ConflictException($"O banco '{clash}' já está no grupo '{other.Name}'.");

        var group = ReplicationGroup.Create(new ReplicationGroupDefinition(
            primary.EnvironmentId, req.Name, primary.Id, req.Secondaries.Select(s => s.ServerId).ToList(),
            req.SynchronizationIntervalSeconds, new LagThresholds(req.WarningLagSeconds, req.CriticalLagSeconds), FailoverMode.Manual,
            selected.Select(d => d.Name).ToList(), req.Secondaries.GroupBy(s => s.ServerId).ToDictionary(g => g.Key, g => g.First().ShippingPath ?? ""),
            req.Secondaries.GroupBy(s => s.ServerId).ToDictionary(g => g.Key, g => g.First().AgentEndpoint)), now);
        await sync.AddGroupAsync(group, ct);

        // Base da réplica (RF083): um backup completo novo de cada banco, enviado pelo primário aos secundários.
        foreach (var db in selected)
            await commands.AddAsync(AgentCommand.Create(primaryAgent.Id, AgentCommandType.BackupFull,
                JsonSerializer.Serialize(new { database = db.Name, instance = db.InstanceName }), $"sync-init:{group.Id:N}:{db.Name}",
                group.Id, now, InitialBackupTtl, requestedByName: actor.Name, target: $"database/{db.Name}"), ct);

        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "sync.group.create", $"sync-group/{group.Id}", "Success",
            $"nome={group.Name} primario={primary.Name} bancos={string.Join(',', group.Databases)} secundarios={req.Secondaries.Count}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.SyncChangedAsync(group.Id, ct);
        return await ToDtoAsync(group, ct);
    }

    public async Task<IReadOnlyList<SyncGroupDto>> ListGroupsAsync(CancellationToken ct)
    {
        var result = new List<SyncGroupDto>();
        foreach (var g in await sync.ListGroupsAsync(ct)) result.Add(await ToDtoAsync(g, ct));
        return result.OrderBy(g => g.Name).ToList();
    }

    public async Task<SyncGroupDto?> GetGroupAsync(Guid id, CancellationToken ct)
        => await sync.GetGroupAsync(id, ct) is { } g ? await ToDtoAsync(g, ct) : null;

    public async Task<IReadOnlyList<SyncOperationDto>> ListOperationsAsync(Guid groupId, int take, CancellationToken ct)
    {
        var g = await sync.GetGroupAsync(groupId, ct) ?? throw new NotFoundException("Grupo não encontrado.");
        var names = await ServerNamesAsync(g, ct);
        return (await sync.ListOperationsAsync(groupId, Math.Clamp(take, 1, 500), ct)).Select(o => new SyncOperationDto(
            o.Id, o.MemberId, names.GetValueOrDefault(g.Members.FirstOrDefault(m => m.Id == o.MemberId)?.ServerId ?? Guid.Empty, ""),
            o.DatabaseName, o.Type.ToString(), o.FileName, Lsn(o.FirstLsn), Lsn(o.LastLsn), o.Succeeded, o.Message, o.OccurredAt)).ToList();
    }

    public Task PauseAsync(Guid groupId, Actor actor, CancellationToken ct) => SetPausedAsync(groupId, true, actor, ct);

    public Task ResumeAsync(Guid groupId, Actor actor, CancellationToken ct) => SetPausedAsync(groupId, false, actor, ct);

    private async Task SetPausedAsync(Guid groupId, bool pause, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await sync.GetGroupAsync(groupId, ct) ?? throw new NotFoundException("Grupo não encontrado.");
        if (!(pause ? g.Pause(now) : g.Resume(now))) return; // idempotente
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, pause ? "sync.pause" : "sync.resume", $"sync-group/{g.Id}", "Success", $"nome={g.Name}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.SyncChangedAsync(g.Id, ct);
    }

    /// <summary>Corrige a pasta de entrega de um secundário (SDD §21.4). O primário reenvia os backups para a pasta nova.</summary>
    private async Task<Domain.Servers.Server> CheckSecondaryAsync(Guid serverId, Version? primaryVersion, IEnumerable<string> groupDatabases, CancellationToken ct)
    {
        var secondary = await servers.GetAsync(serverId, ct) ?? throw new NotFoundException("Servidor secundário não encontrado.");
        if (secondary.Agent is not { IsRevoked: false, CertificateThumbprint: not null })
            throw new ConflictException($"O agente de {secondary.Name} não está apto (precisa do canal mTLS).");
        var secondaryDbs = await databases.ListAsync(secondary.Id, ct);
        if (MaxVersion(secondaryDbs) is { } sv && primaryVersion is { } pv && sv < pv)
            throw new DomainException($"A versão do SQL Server de {secondary.Name} ({sv}) é menor que a do primário ({pv}).");
        foreach (var name in groupDatabases)
            if (secondaryDbs.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)) is { } existing
                && !string.Equals(existing.State, "RESTORING", StringComparison.OrdinalIgnoreCase))
                throw new ConflictException($"{secondary.Name} já tem o banco '{name}' ({existing.State}); a réplica nunca sobrescreve um banco em uso.");
        return secondary;
    }

    /// <summary>
    /// SDD §35 (D70): inclui um secundário num grupo existente, com as mesmas conferências da criação. Os outros
    /// membros não mudam e nenhum backup extra é pedido: o novo começa pelos completos que o primário já envia.
    /// </summary>
    public async Task<SyncGroupDto> AddSecondaryAsync(Guid groupId, SyncSecondaryRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await sync.GetGroupAsync(groupId, ct) ?? throw new NotFoundException("Grupo não encontrado.");
        if (g.Members.Any(m => m.ServerId == req.ServerId)) throw new DomainException("Este servidor já faz parte do grupo.");
        var primaryServerId = g.Members.Single(m => m.Id == g.PrimaryMemberId).ServerId;
        var secondary = await CheckSecondaryAsync(req.ServerId, MaxVersion(await databases.ListAsync(primaryServerId, ct)), g.Databases, ct);
        foreach (var other in (await sync.ListGroupsAsync(ct)).Where(o => o.Id != g.Id))
            if (other.Members.Any(m => m.ServerId == req.ServerId)
                && other.Databases.Intersect(g.Databases, StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } clash)
                throw new ConflictException($"O banco '{clash}' já está no grupo '{other.Name}'.");

        var m = g.AddSecondary(req.ServerId, req.ShippingPath, req.AgentEndpoint, now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "sync.group.add-secondary", $"sync-group/{g.Id}", "Success",
            $"nome={g.Name} servidor={secondary.Name} envio={Describe(m)}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.SyncChangedAsync(g.Id, ct);
        return await ToDtoAsync(g, ct);
    }

    public Task<SyncGroupDto> ChangeShippingPathAsync(Guid groupId, Guid memberId, string shippingPath, Actor actor, CancellationToken ct)
        => ChangeAsync(groupId, memberId, actor, (g, now) => g.ChangeShippingPath(memberId, shippingPath ?? "", now), ct);

    /// <summary>Pasta e modo de envio do secundário (SDD §21.4, §23): com endpoint do agente, envio direto por mTLS.</summary>
    public Task<SyncGroupDto> ChangeShippingPathAsync(Guid groupId, Guid memberId, ChangeShippingPathRequest req, Actor actor, CancellationToken ct)
        => ChangeAsync(groupId, memberId, actor, (g, now) => g.ChangeShippingPath(memberId, req.ShippingPath ?? "", now, req.AgentEndpoint), ct);

    private async Task<SyncGroupDto> ChangeAsync(Guid groupId, Guid memberId, Actor actor, Func<ReplicationGroup, DateTimeOffset, bool> change, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await sync.GetGroupAsync(groupId, ct) ?? throw new NotFoundException("Grupo não encontrado.");
        var m = g.Members.FirstOrDefault(x => x.Id == memberId);
        var before = Describe(m);
        if (change(g, now))
        {
            await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "sync.group.shipping-path", $"sync-group/{g.Id}", "Success",
                $"nome={g.Name} membro={memberId} antes={before} depois={Describe(m)}", now), ct);
            await servers.SaveChangesAsync(ct);
            await _notifier.SyncChangedAsync(g.Id, ct);
        }
        return await ToDtoAsync(g, ct);
    }

    private static string Describe(ReplicationMember? m)
        => m is null ? "" : m.AgentEndpoint is { } e ? $"direto:{e}{(m.ShippingPath is { } p ? " " + p : "")}" : m.ShippingPath ?? "";

    /// <summary>Exclui o grupo (SDD §21.4): os agentes param de enviar e restaurar. As cópias nos secundários ficam como estão.</summary>
    public async Task RemoveGroupAsync(Guid groupId, string reason, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await sync.GetGroupAsync(groupId, ct) ?? throw new NotFoundException("Grupo não encontrado.");
        g.Remove(reason, now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "sync.group.remove", $"sync-group/{g.Id}", "Success",
            $"nome={g.Name} motivo={g.RemovalReason}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.SyncChangedAsync(g.Id, ct);
    }

    public static readonly TimeSpan FolderCommandTtl = TimeSpan.FromMinutes(2);

    /// <summary>Pede ao agente do servidor a árvore de pastas permitidas (SDD §21.5). O resultado sai em /operations/{id}.</summary>
    public Task<OperationAcceptedDto> RequestFolderBrowseAsync(Guid serverId, Actor actor, CancellationToken ct)
        => QueueFolderCommandAsync(serverId, AgentCommandType.BrowseFolders, "{}", "sync.folders.browse", null, actor, ct);

    /// <summary>Pede ao agente que grave e apague um arquivo de teste na pasta (SDD §21.5).</summary>
    public Task<OperationAcceptedDto> RequestShippingPathTestAsync(Guid serverId, string path, Actor actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Trim().Length > ReplicationGroup.MaxPathLength) throw new DomainException("Informe a pasta a testar.");
        var p = path.Trim();
        return QueueFolderCommandAsync(serverId, AgentCommandType.TestShippingPath, JsonSerializer.Serialize(new { path = p }), "sync.path.test", p, actor, ct);
    }

    private async Task<OperationAcceptedDto> QueueFolderCommandAsync(Guid serverId, AgentCommandType type, string payload, string auditAction,
        string? path, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var server = await servers.GetAsync(serverId, ct) ?? throw new NotFoundException("Servidor não encontrado.");
        if (server.Agent is not { IsRevoked: false, CertificateThumbprint: not null } agent)
            throw new ConflictException($"O agente de {server.Name} não está apto a receber comandos.");
        var cmd = AgentCommand.Create(agent.Id, type, payload, Guid.CreateVersion7(now).ToString(), Guid.CreateVersion7(now), now, FolderCommandTtl,
            requestedByName: actor.Name, target: path is null ? "pastas" : $"pasta/{path}");
        await commands.AddAsync(cmd, ct);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, auditAction, $"server/{server.Id}", "Requested",
            $"operation={cmd.Id}{(path is null ? "" : $" pasta={path}")}", now), ct);
        await servers.SaveChangesAsync(ct);
        return new OperationAcceptedDto(cmd.Id, cmd.Status.ToString(), cmd.CommandType.ToString(), "Pedido enviado ao agente.");
    }

    // ---- Canal do agente ----

    public async Task<IReadOnlyList<SyncAssignment>> GetAssignmentsAsync(Guid agentId, string thumbprint, CancellationToken ct)
    {
        var server = await servers.AuthenticateCertificateAsync(agentId, thumbprint, clock.UtcNow, ct);
        var result = new List<SyncAssignment>();
        foreach (var g in await sync.ListGroupsAsync(ct))
        {
            var primaryEndpoint = g.WriteEndpoint;
            if (g.MemberFor(server.Id) is not { } member)
            {
                if (g.WitnessServerIds.Contains(server.Id))
                    result.Add(new SyncAssignment(g.Id, g.Name, "Witness", [], [], g.IsPaused, g.SynchronizationIntervalSeconds, g.Generation, primaryEndpoint));
                continue;
            }
            var assignment = member.Role switch
            {
                MemberRole.Primary => new SyncAssignment(g.Id, g.Name, "Primary", g.Databases.ToList(),
                    g.Members.Where(m => m.Role == MemberRole.Secondary && m.AgentEndpoint is null && m.ShippingPath is not null).Select(m => m.ShippingPath!).ToList(),
                    g.IsPaused, g.SynchronizationIntervalSeconds, g.Generation, primaryEndpoint,
                    // Failover automático (SDD §22.5): o primário se isola sozinho quando pedido ou quando fica isolado.
                    Automatic: g.FailoverMode == FailoverMode.Automatic,
                    FenceRequested: g.FailoverMode == FailoverMode.Automatic && g.SuspectedSince is not null,
                    PeerEndpoints: g.Members.Where(m => m.Role == MemberRole.Secondary && m.SqlEndpoint is not null).Select(m => m.SqlEndpoint!).ToList(),
                    Targets: await TargetsAsync(g, ct)),
                MemberRole.Secondary => new SyncAssignment(g.Id, g.Name, "Secondary", g.Databases.ToList(), [], g.IsPaused,
                    g.SynchronizationIntervalSeconds, g.Generation, primaryEndpoint, AllowedSenders: await SendersAsync(g, ct)),
                // Antigo primário isolado (CT013): o agente põe os bancos em READ_ONLY e não envia nada.
                _ => new SyncAssignment(g.Id, g.Name, "Fenced", g.Databases.ToList(), [], g.IsPaused, g.SynchronizationIntervalSeconds, g.Generation, null)
            };
            result.Add(assignment);
        }
        return result;
    }

    /// <summary>Destinos do primário (SDD §23): envio direto leva o agente e o thumbprint vigente do receptor.</summary>
    private async Task<IReadOnlyList<ShippingTarget>> TargetsAsync(ReplicationGroup g, CancellationToken ct)
    {
        var list = new List<ShippingTarget>();
        foreach (var m in g.Members.Where(m => m.Role == MemberRole.Secondary && (m.AgentEndpoint is not null || m.ShippingPath is not null)))
        {
            var agent = m.AgentEndpoint is null ? null : (await servers.GetAsync(m.ServerId, ct))?.Agent;
            var usable = agent is { IsRevoked: false, CertificateThumbprint: not null };
            list.Add(new ShippingTarget(m.ServerId, m.ShippingPath, m.AgentEndpoint, usable ? agent!.Id : null, usable ? agent!.CertificateThumbprint : null));
        }
        return list;
    }

    /// <summary>Quem o receptor do secundário aceita: só o agente do primário atual, pelo certificado vigente (SDD §23.2, D15/D16).</summary>
    private async Task<IReadOnlyList<PeerSender>> SendersAsync(ReplicationGroup g, CancellationToken ct)
    {
        var primary = g.Members.FirstOrDefault(m => m.Id == g.PrimaryMemberId);
        var agent = primary is null ? null : (await servers.GetAsync(primary.ServerId, ct))?.Agent;
        return agent is { IsRevoked: false, CertificateThumbprint: { } thumb } ? [new PeerSender(agent.Id, thumb)] : [];
    }

    public async Task ReportStatusAsync(Guid agentId, string thumbprint, SyncStatusReport report, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var server = await servers.AuthenticateCertificateAsync(agentId, thumbprint, now, ct);
        var g = await sync.GetGroupAsync(report.GroupId, ct) ?? throw new NotFoundException("Grupo não encontrado.");
        var member = g.MemberFor(server.Id);
        var isWitness = member is null && g.WitnessServerIds.Contains(server.Id);
        if (member is not { Role: MemberRole.Secondary or MemberRole.Primary } && !isWitness)
            throw new ConflictException("Este servidor não tem papel ativo no grupo.");

        // Votos de quórum (SDD §16.2): o primário diz se alcança o próprio SQL; secundários e testemunhas sondam o primário.
        if (member?.Role == MemberRole.Primary && report.SqlReachable is { } reachable)
            await RecordVoteAsync(g, server.Id, !reachable, reachable ? 0 : 1, now, ct);
        if (member?.Role == MemberRole.Primary && report.SelfFenced is { } selfFenced && (g.PrimarySelfFencedAt is not null) != selfFenced)
        {
            g.RecordPrimarySelfFence(selfFenced, now);
            await audit.RecordAsync(new AuditRecord($"agent/{agentId}", "mtls", selfFenced ? "failover.automatic.self-fenced" : "failover.automatic.self-unfenced",
                $"sync-group/{g.Id}/server/{server.Id}", "Success", selfFenced ? "bancos do grupo em READ_ONLY" : "bancos do grupo de volta a READ_WRITE", now), ct);
        }
        if (member?.Role != MemberRole.Primary && report.Probe is { } probe)
            await RecordVoteAsync(g, server.Id, probe.PrimaryUnavailable, probe.ConsecutiveFailures, now, ct);

        if (member is not { Role: MemberRole.Secondary })
        {
            await servers.SaveChangesAsync(ct);
            return;
        }

        bool InGroup(string db) => g.Databases.Contains(db, StringComparer.OrdinalIgnoreCase);
        string Canonical(string db) => g.Databases.First(d => string.Equals(d, db, StringComparison.OrdinalIgnoreCase));

        var states = await sync.ListStatesAsync(g.Id, ct);
        foreach (var r in report.Replicas.Where(r => InGroup(r.DatabaseName)))
        {
            var rep = new ReplicaReport(Canonical(r.DatabaseName), r.SqlState, r.RestoredLsn, r.LastRestoredBackupFinishedAt, r.PendingFiles, r.BlockReason, r.LastError);
            var current = states.FirstOrDefault(s => s.MemberId == member.Id && string.Equals(s.DatabaseName, rep.DatabaseName, StringComparison.OrdinalIgnoreCase));
            var wasBlocked = current?.BlockReason;
            if (current is null) await sync.AddStateAsync(ReplicaState.Create(g.Id, member.Id, server.Id, rep, now), ct);
            else current.Apply(rep, now);

            if (rep.BlockReason is { } reason && reason != wasBlocked)
                await audit.RecordAsync(new AuditRecord($"agent/{agentId}", "mtls", "sync.chain.blocked", $"sync-group/{g.Id}/server/{server.Id}/database/{rep.DatabaseName}",
                    "Failed", $"motivo={reason} lsn={Lsn(rep.RestoredLsn)}", now), ct);
            g.RecordProgress(rep.RestoredLsn is null ? null : rep.LastRestoredBackupFinishedAt, now);
        }

        foreach (var o in report.Operations.Where(o => InGroup(o.DatabaseName)).Take(MaxOperationsPerReport))
        {
            if (!Enum.TryParse<ReplicationOperationType>(o.Type, ignoreCase: false, out var type)) continue;
            var op = ReplicationOperation.Create(g.Id, member.Id, Canonical(o.DatabaseName), type, o.FileName, o.BackupSetUuid, o.FirstLsn, o.LastLsn,
                o.Succeeded, o.Message, o.OccurredAt, now);
            if (await sync.OperationExistsAsync(member.Id, op.IdempotencyKey, ct)) continue; // CT010
            await sync.AddOperationAsync(op, ct);
            if (type == ReplicationOperationType.Rejected)
                await audit.RecordAsync(new AuditRecord($"agent/{agentId}", "mtls", "sync.file.rejected", $"sync-group/{g.Id}/server/{server.Id}/database/{op.DatabaseName}",
                    "Failed", $"arquivo={op.FileName} motivo={op.Message}", now), ct);
        }

        var all = await sync.ListStatesAsync(g.Id, ct);
        g.UpdateStatus(ReplicaHealth.Worst(Replicas(g, all).Select(x => ReplicaHealth.Evaluate(g, x.State, now).State)), now);
        await servers.SaveChangesAsync(ct);
        await _notifier.SyncChangedAsync(g.Id, ct);
    }

    private async Task RecordVoteAsync(ReplicationGroup g, Guid voterId, bool unavailable, int failures, DateTimeOffset now, CancellationToken ct)
    {
        var votes = await sync.ListVotesAsync(g.Id, ct);
        if (votes.FirstOrDefault(v => v.VoterId == voterId) is { } existing) existing.Update(g.PrimaryMemberId, unavailable, failures, now);
        else await sync.AddVoteAsync(QuorumVoteRecord.Create(g.Id, voterId, g.PrimaryMemberId, unavailable, failures, now), ct);
    }

    // ---- Projeções ----

    private static IEnumerable<(ReplicationMember Member, string Database, ReplicaState? State)> Replicas(ReplicationGroup g, IReadOnlyList<ReplicaState> states)
        => from m in g.Members.Where(m => m.Role == MemberRole.Secondary)
           from db in g.Databases
           select (m, db, states.FirstOrDefault(s => s.MemberId == m.Id && string.Equals(s.DatabaseName, db, StringComparison.OrdinalIgnoreCase)));

    private async Task<Dictionary<Guid, string>> ServerNamesAsync(ReplicationGroup g, CancellationToken ct)
    {
        var names = new Dictionary<Guid, string>();
        foreach (var m in g.Members) names[m.ServerId] = (await servers.GetAsync(m.ServerId, ct))?.Name ?? "";
        return names;
    }

    private async Task<SyncGroupDto> ToDtoAsync(ReplicationGroup g, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var names = await ServerNamesAsync(g, ct);
        var replicas = Replicas(g, await sync.ListStatesAsync(g.Id, ct)).Select(x =>
        {
            var health = ReplicaHealth.Evaluate(g, x.State, now);
            return new ReplicaDto(x.Member.Id, x.Member.ServerId, names.GetValueOrDefault(x.Member.ServerId, ""), x.Member.ShippingPath ?? "", x.Database,
                health.State.ToString(), x.State?.SqlState, health.LagSeconds, health.RecoveryPoint, x.State?.PendingFiles ?? 0, Lsn(x.State?.RestoredLsn),
                x.State?.BlockReason, x.State?.LastError, x.State?.ReportedAt);
        }).ToList();
        var primary = g.Members.Single(m => m.Id == g.PrimaryMemberId);
        return new SyncGroupDto(g.Id, g.Name, primary.ServerId, names.GetValueOrDefault(primary.ServerId, ""), g.Databases.ToList(),
            ReplicaHealth.Worst(replicas.Select(r => Enum.Parse<SynchronizationState>(r.State))).ToString(), g.IsPaused,
            g.SynchronizationIntervalSeconds, g.WarningLagSeconds, g.CriticalLagSeconds,
            replicas.Max(r => r.LagSeconds), g.LastSuccessfulRestoreAt, replicas, g.CreatedAt, g.Generation, g.WriteEndpoint,
            g.Members.Select(m => new SyncMemberDto(m.Id, m.ServerId, names.GetValueOrDefault(m.ServerId, ""), m.Role.ToString(), m.SqlEndpoint, m.ShippingPath, m.AgentEndpoint)).ToList(),
            await WitnessesAsync(g, ct), g.SingleOperatorEnabledBy, g.SingleOperatorEnabledAt);
    }

    private async Task<IReadOnlyList<SyncWitnessDto>> WitnessesAsync(ReplicationGroup g, CancellationToken ct)
    {
        var list = new List<SyncWitnessDto>();
        foreach (var id in g.WitnessServerIds) list.Add(new SyncWitnessDto(id, (await servers.GetAsync(id, ct))?.Name ?? ""));
        return list;
    }

    private static Version? MaxVersion(IEnumerable<SqlDatabase> dbs)
        => dbs.Select(d => Version.TryParse(d.Version, out var v) ? v : null).Where(v => v is not null).Max();

    private static string? Lsn(decimal? v) => v?.ToString("0", CultureInfo.InvariantCulture);
}
