using Bonomi.BIM.Contracts.Sync;
using System.Globalization;
using System.Text.Json;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Agents;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Sync;
using Bonomi.BIM.Contracts.Failover;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.Application.Failover;

public interface IFailoverRepository
{
    Task AddAsync(FailoverExecution operation, CancellationToken ct);
    Task<FailoverExecution?> GetAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<FailoverExecution>> ListAsync(Guid? groupId, int take, CancellationToken ct);
    Task<IReadOnlyList<FailoverExecution>> ListByStatusAsync(FailoverExecutionStatus status, CancellationToken ct);
    Task<bool> HasActiveAsync(Guid groupId, CancellationToken ct);
    Task AddRehearsalAsync(FailoverRehearsalRecord rehearsal, CancellationToken ct);
    Task<IReadOnlyList<FailoverRehearsalRecord>> ListRehearsalsAsync(Guid? groupId, int take, CancellationToken ct);
}

/// <summary>
/// Failover, troca planejada e reconstrução (MOD-08, SDD §16): pedido validado → aprovação por outra pessoa →
/// execução por etapas, avançada pelo orquestrador. Cada etapa com agente vira um AgentCommand de chave fixa,
/// então reiniciar a API no meio não repete nada (CT024).
/// </summary>
public sealed partial class FailoverService(
    IServerRepository servers, IDatabaseRepository databases, ISyncRepository sync, IFailoverRepository failovers,
    IAgentCommandRepository commands, IAuditLog audit, IClock clock, IRealtimeNotifier? notifier = null,
    IOperatorMfa? mfa = null)
{
    public static readonly TimeSpan VoteMaxAge = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan HeartbeatStale = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CommandTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan SynchronizationTimeout = TimeSpan.FromMinutes(30);
    /// <summary>
    /// Tempo que uma réplica reconstruída pode ficar com a cadeia quebrada antes de bloquear: um completo antigo pode chegar
    /// antes do completo da reconstrução, e o agente recomeça pelo novo assim que ele chega (suíte de desastre, sprint 8).
    /// </summary>
    public static readonly TimeSpan ChainBreakGrace = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IRealtimeNotifier _notifier = notifier ?? NullRealtimeNotifier.Instance;

    // ---- Configuração e quórum ----

    public async Task ConfigureAsync(Guid groupId, FailoverSettingsRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await GroupAsync(groupId, ct);
        foreach (var w in req.WitnessServerIds ?? [])
            if (await servers.GetAsync(w, ct) is not { Agent: { IsRevoked: false, CertificateThumbprint: not null } })
                throw new DomainException("Cada testemunha precisa de um agente ativo no canal mTLS.");
        g.ConfigureFailover((req.Endpoints ?? []).GroupBy(e => e.ServerId).ToDictionary(e => e.Key, e => e.Last().SqlEndpoint), req.WitnessServerIds ?? [], now,
            (req.Endpoints ?? []).Where(e => e.AgentEndpoint is not null).GroupBy(e => e.ServerId).ToDictionary(e => e.Key, e => e.Last().AgentEndpoint));
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "failover.settings", $"sync-group/{g.Id}", "Success",
            $"testemunhas={g.WitnessServerIds.Count} endpoint={g.WriteEndpoint}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.SyncChangedAsync(g.Id, ct);
    }

    public async Task<QuorumDto> GetQuorumAsync(Guid groupId, CancellationToken ct)
        => (await QuorumAsync(await GroupAsync(groupId, ct), clock.UtcNow, ct)).Dto;

    private async Task<(QuorumDecision Decision, QuorumDto Dto)> QuorumAsync(ReplicationGroup g, DateTimeOffset now, CancellationToken ct)
    {
        var (decision, dto, _) = await QuorumWithVotesAsync(g, now, ct);
        return (decision, dto);
    }

    private async Task<(QuorumDecision Decision, QuorumDto Dto, IReadOnlyList<QuorumVote> Votes)> QuorumWithVotesAsync(ReplicationGroup g, DateTimeOffset now, CancellationToken ct)
    {
        var records = (await sync.ListVotesAsync(g.Id, ct)).Where(v => v.SubjectMemberId == g.PrimaryMemberId).ToList();
        var primaryServer = await servers.GetAsync(g.Members.Single(m => m.Id == g.PrimaryMemberId).ServerId, ct);

        // Voto do BIM: agente do primário sem heartbeat, ou o próprio agente dizendo que não alcança o SQL Server.
        var heartbeatLost = primaryServer?.LastHeartbeatAt is not { } hb || now - hb > HeartbeatStale;
        var selfReport = records.FirstOrDefault(r => r.VoterId == primaryServer?.Id && now - r.ObservedAt <= VoteMaxAge);
        var bimVote = new QuorumVote(ReplicationGroup.BimVoterId, g.PrimaryMemberId, heartbeatLost || selfReport?.PrimaryUnavailable == true, now);
        var votes = records.Select(r => r.ToVote()).Append(bimVote).ToList();

        var voterIds = g.VoterIds;
        var configured = voterIds.Count >= QuorumEvaluator.MinimumVoters;
        var decision = configured
            ? QuorumEvaluator.Evaluate(voterIds, votes, now, VoteMaxAge)
            : new QuorumDecision(false, 0, QuorumEvaluator.MinimumVoters / 2 + 1, null);

        var voters = new List<QuorumVoterDto>();
        foreach (var id in voterIds)
        {
            if (id == ReplicationGroup.BimVoterId)
            {
                voters.Add(new QuorumVoterDto(id, "BIM", "Bim", bimVote.PrimaryUnavailable, heartbeatLost ? 1 : 0, now));
                continue;
            }
            var r = records.FirstOrDefault(x => x.VoterId == id && now - x.ObservedAt <= VoteMaxAge);
            var kind = g.WitnessServerIds.Contains(id) ? "Witness" : "Secondary";
            voters.Add(new QuorumVoterDto(id, (await servers.GetAsync(id, ct))?.Name ?? "", kind, r?.PrimaryUnavailable, r?.ConsecutiveFailures ?? 0, r?.ObservedAt));
        }
        return (decision, new QuorumDto(g.Id, configured, decision.Reached, decision.Votes, decision.Required, voters), votes);
    }

    // ---- Validação e pedido ----

    public async Task<FailoverValidationDto> ValidateAsync(ValidateFailoverRequest req, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await GroupAsync(req.GroupId, ct);
        var target = g.MemberFor(req.TargetServerId) ?? throw new DomainException("O alvo não é membro do grupo.");
        var check = await CheckAsync(g, target, req.Planned, approval: null, fencing: null, now, ct);
        return check.ToDto(g.Generation, ignoreApprovalAndFencing: true);
    }

    /// <summary>
    /// Ensaio guiado (RF113, SDD §26, D32–D34): as mesmas verificações do pedido real, etapa por etapa, sem criar operação,
    /// sem comando para agente e sem mudar o grupo. Fica auditado e no histórico de ensaios.
    /// </summary>
    public async Task<RehearsalDto> RehearseAsync(RehearsalRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await GroupAsync(req.GroupId, ct);
        var target = g.MemberFor(req.TargetServerId) ?? throw new DomainException("O alvo não é membro do grupo.");
        var check = await CheckAsync(g, target, req.Planned, approval: null, fencing: null, now, ct);
        var primary = g.Members.Single(m => m.Id == g.PrimaryMemberId);
        var pastRto = (await failovers.ListAsync(g.Id, 50, ct))
            .Where(o => o.Kind != FailoverKind.Rebuild && o.Status == FailoverExecutionStatus.Succeeded && o.ObservedRto is not null)
            .OrderByDescending(o => o.FinishedAt).Select(o => (int)o.ObservedRto!.Value.TotalSeconds).ToList();
        int? loss = check.RecoveryPoint is { } rp && check.PrimaryLastBackupAt is { } lb ? (int)Math.Max(0, (lb - rp).TotalSeconds) : null;
        var plan = FailoverRehearsal.Plan(new RehearsalFacts(req.Planned, check.Reasons, await AgentOnlineAsync(primary.ServerId, now, ct),
            target.ShippingPath, g.WriteEndpoint, target.SqlEndpoint, loss, pastRto, target.AgentEndpoint is not null));

        var targetName = (await servers.GetAsync(target.ServerId, ct))?.Name ?? "";
        var record = FailoverRehearsalRecord.Create(g.Id, target.ServerId, req.Planned, plan.Ready, actor.Name, now, "{}");
        var dto = new RehearsalDto(record.Id, g.Id, g.Name, target.ServerId, targetName, req.Planned, plan.Ready,
            plan.Steps.Select(st => new RehearsalStepDto(st.Type.ToString(), st.Status.ToString(), st.Title, st.Explanation)).ToList(),
            plan.EstimatedRtoSeconds, plan.RtoBasis, plan.EstimatedLossSeconds, plan.Blockers, check.Quorum, actor.Name, now);
        record = FailoverRehearsalRecord.Create(g.Id, target.ServerId, req.Planned, plan.Ready, actor.Name, now, JsonSerializer.Serialize(dto with { Id = record.Id }, Json));
        await failovers.AddRehearsalAsync(record, ct);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "failover.rehearsal", $"sync-group/{g.Id}", "Success",
            $"{(req.Planned ? "troca planejada" : "failover")} para {target.ServerId}: {(plan.Ready ? "pronto" : "bloqueado (" + string.Join(",", plan.Blockers) + ")")}"
            + $" rto_estimado={plan.EstimatedRtoSeconds}s", now), ct);
        await servers.SaveChangesAsync(ct);
        return JsonSerializer.Deserialize<RehearsalDto>(record.ResultJson, Json)!;
    }

    public async Task<IReadOnlyList<RehearsalDto>> ListRehearsalsAsync(Guid? groupId, CancellationToken ct)
        => (await failovers.ListRehearsalsAsync(groupId, 20, ct)).OrderByDescending(r => r.At)
            .Select(r => JsonSerializer.Deserialize<RehearsalDto>(r.ResultJson, Json)!).ToList();

    public async Task<FailoverDto> RequestFailoverAsync(CreateFailoverRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await GroupAsync(req.GroupId, ct);
        var target = g.MemberFor(req.TargetServerId) ?? throw new DomainException("O alvo não é membro do grupo.");
        if (await failovers.HasActiveAsync(g.Id, ct)) throw new ConflictException("Já existe uma operação de failover em andamento neste grupo.");

        FencingDeclaration? declaration = null;
        if (!req.Planned)
        {
            if (!Enum.TryParse<FencingMethod>(req.FencingMethod, ignoreCase: false, out var method))
                throw new DomainException("Informe o método de isolamento do primário (fencing).");
            declaration = new FencingDeclaration(method, req.FencingEvidence ?? "");
        }
        var kind = req.Planned ? FailoverKind.PlannedSwitchover : FailoverKind.Failover;
        var former = g.Members.Single(m => m.Id == g.PrimaryMemberId);
        var op = FailoverExecution.Request(kind, g.Id, target.Id, g.Generation, actor.UserId ?? Guid.Empty, actor.Name, now, declaration, req.FormerPrimaryShippingPath,
            directShipping: former.AgentEndpoint is not null);

        var fencing = declaration is null ? null : new FencingProof(g.PrimaryMemberId, declaration.Method, true, g.Generation, now);
        var check = await CheckAsync(g, target, req.Planned, approval: null, fencing, now, ct);
        var reasons = check.Reasons.Where(r => r != nameof(FailoverBlockReason.ApprovalMissing)).ToList();
        if (reasons.Count > 0)
        {
            // CT014 (sem quórum) e CT015 (sem isolamento): bloqueia e audita, sem criar a operação.
            await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "failover.blocked", $"sync-group/{g.Id}", "Failed",
                $"alvo={target.ServerId} motivos={string.Join(',', reasons)}", now), ct);
            await servers.SaveChangesAsync(ct);
            throw new ConflictException("Failover bloqueado: " + string.Join(", ", reasons.Select(Describe)));
        }

        await failovers.AddAsync(op, ct);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, req.Planned ? "failover.switchover.request" : "failover.request",
            $"failover/{op.Id}", "Success",
            $"grupo={g.Name} alvo={target.ServerId} geracao={g.Generation}{(declaration is null ? "" : $" fencing={declaration.Method} evidencia={declaration.Evidence}")}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.FailoverChangedAsync(op.Id, ct);
        return await ToDtoAsync(op, ct);
    }

    public async Task<FailoverDto> RequestRebuildAsync(CreateFailbackRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await GroupAsync(req.GroupId, ct);
        var member = g.MemberFor(req.ServerId) ?? throw new DomainException("O servidor não é membro do grupo.");
        if (member.Role != MemberRole.Fenced) throw new ConflictException("Só um membro isolado (antigo primário) é reconstruído.");
        if (await failovers.HasActiveAsync(g.Id, ct)) throw new ConflictException("Já existe uma operação de failover em andamento neste grupo.");

        var op = FailoverExecution.Request(FailoverKind.Rebuild, g.Id, member.Id, g.Generation, actor.UserId ?? Guid.Empty, actor.Name, now, null, req.ShippingPath,
            directShipping: member.AgentEndpoint is not null);
        await failovers.AddAsync(op, ct);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "failback.request", $"failover/{op.Id}", "Success",
            $"grupo={g.Name} servidor={member.ServerId} {(op.ShippingPath is null ? $"direto={member.AgentEndpoint}" : $"pasta={op.ShippingPath}")}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.FailoverChangedAsync(op.Id, ct);
        return await ToDtoAsync(op, ct);
    }

    // ---- Aprovação e execução ----

    public async Task<FailoverDto> ApproveAsync(Guid id, Actor actor, CancellationToken ct, string? mfaCode = null)
    {
        var now = clock.UtcNow;
        var op = await OperationAsync(id, ct);
        var g = await GroupAsync(op.ReplicationGroupId, ct);
        if (g.Generation != op.BaseGeneration) throw new ConflictException("A geração do grupo mudou desde o pedido. Peça de novo.");
        var roles = actor.Roles ?? [];
        var role = roles.Contains(nameof(AccessRole.SuperAdmin)) ? AccessRole.SuperAdmin
            : roles.Contains(nameof(AccessRole.Approver)) ? AccessRole.Approver
            : throw new ForbiddenException("Só os perfis Approver ou SuperAdmin aprovam.");
        var approver = actor.UserId ?? throw new ForbiddenException("Aprovação exige um usuário identificado.");
        var self = approver == op.RequestedBy && g.IsSingleOperator && op.Status == FailoverExecutionStatus.AwaitingApproval;
        if (self) await ConfirmOperatorAsync(actor, mfaCode, "failover.approve", $"failover/{op.Id}", ct);
        op.Approve(approver, actor.Name, role, now, singleOperatorConfirmed: self);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "failover.approve", $"failover/{op.Id}", "Success",
            $"tipo={op.Kind} perfil={role} valida_ate={op.ApprovalExpiresAt:O}{(self ? " operador_unico=sim mfa=sim" : "")}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.FailoverChangedAsync(op.Id, ct);
        return await ToDtoAsync(op, ct);
    }

    public async Task<FailoverDto> ExecuteAsync(Guid id, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var op = await OperationAsync(id, ct);
        if (op.IsSelfApproved && !(await GroupAsync(op.ReplicationGroupId, ct)).IsSingleOperator)
            throw new DomainException("O modo operador único foi desligado depois da aprovação. Outra pessoa precisa aprovar.");
        op.Begin(now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "failover.execute", $"failover/{op.Id}", "Success", $"tipo={op.Kind}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.FailoverChangedAsync(op.Id, ct);
        return await ToDtoAsync(op, ct);
    }

    public async Task<FailoverDto> ResumeAsync(Guid id, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var op = await OperationAsync(id, ct);
        var step = op.Steps.FirstOrDefault(s => s.Status == FailoverStepStatus.Failed)?.Type;
        op.Retry(now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "failover.resume", $"failover/{op.Id}", "Success", $"etapa={step}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.FailoverChangedAsync(op.Id, ct);
        return await ToDtoAsync(op, ct);
    }

    public async Task<FailoverDto> CancelAsync(Guid id, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var op = await OperationAsync(id, ct);
        op.Cancel(now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "failover.cancel", $"failover/{op.Id}", "Success", $"tipo={op.Kind}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.FailoverChangedAsync(op.Id, ct);
        return await ToDtoAsync(op, ct);
    }

    public async Task<IReadOnlyList<FailoverDto>> ListAsync(Guid? groupId, int take, CancellationToken ct)
    {
        var list = new List<FailoverDto>();
        foreach (var op in await failovers.ListAsync(groupId, Math.Clamp(take, 1, 200), ct)) list.Add(await ToDtoAsync(op, ct));
        return list;
    }

    public async Task<FailoverDto?> GetAsync(Guid id, CancellationToken ct)
        => await failovers.GetAsync(id, ct) is { } op ? await ToDtoAsync(op, ct) : null;

    public async Task<IReadOnlyList<Guid>> ListRunningAsync(CancellationToken ct)
        => (await failovers.ListByStatusAsync(FailoverExecutionStatus.Running, ct)).Select(o => o.Id).ToList();

    // ---- Orquestração ----

    /// <summary>
    /// Avança a operação o quanto puder sem esperar: conclui etapas do BIM e as etapas cujo comando de agente já
    /// terminou. Devolve true se algo mudou. Chamado pelo orquestrador a cada poucos segundos.
    /// </summary>
    public async Task<bool> AdvanceAsync(Guid id, CancellationToken ct)
    {
        var changed = false;
        for (var i = 0; i < 12; i++)
        {
            var op = await OperationAsync(id, ct);
            if (op.Status != FailoverExecutionStatus.Running || op.NextStep is not { } step) break;
            var now = clock.UtcNow;
            var before = (op.Status, op.NextStep);
            string? error;
            try { error = await RunStepAsync(op, step, now, ct); }
            catch (DomainException ex) { error = ex.Message; }
            if (error is not null) op.FailStep(step, error, now);
            if ((op.Status, op.NextStep) == before && error is null) { await servers.SaveChangesAsync(ct); break; } // aguardando agente

            var result = error is null ? "Success" : "Failed";
            await audit.RecordAsync(new AuditRecord("bim", "orchestrator", $"failover.step.{step}", $"failover/{op.Id}", result,
                error ?? op.Steps.First(s => s.Type == step).Detail, now), ct);
            if (op.Status == FailoverExecutionStatus.Succeeded)
            {
                await audit.RecordAsync(new AuditRecord("bim", "orchestrator", "failover.succeeded", $"failover/{op.Id}", "Success",
                    $"tipo={op.Kind} rto_s={(int?)op.ObservedRto?.TotalSeconds} rpo_s={op.ObservedRpoSeconds}{(op.IsAutomatic ? " automatico=sim" : "")}", now), ct);
                if (op.IsAutomatic) await ReturnToManualAsync(op, now, ct);
            }
            await servers.SaveChangesAsync(ct);
            await _notifier.FailoverChangedAsync(op.Id, ct);
            await _notifier.SyncChangedAsync(op.ReplicationGroupId, ct);
            changed = true;
            if (error is not null) break;
        }
        return changed;
    }

    /// <summary>Executa ou acompanha uma etapa. Devolve o erro, ou null (concluída ou aguardando).</summary>
    private async Task<string?> RunStepAsync(FailoverExecution op, FailoverStepType step, DateTimeOffset now, CancellationToken ct)
    {
        var g = await GroupAsync(op.ReplicationGroupId, ct);
        op.MarkStepStarted(step, now);
        var target = g.Members.Single(m => m.Id == op.TargetMemberId);
        var dbs = g.Databases.ToList();

        switch (step)
        {
            case FailoverStepType.ValidateConditions:
            {
                if (g.Generation != op.BaseGeneration) return $"A geração mudou ({op.BaseGeneration} → {g.Generation}).";
                if (op.Kind == FailoverKind.Rebuild)
                {
                    if (target.Role != MemberRole.Fenced) return "O membro não está mais isolado.";
                    if (!await AgentOnlineAsync(target.ServerId, now, ct)) return "O agente do servidor a reconstruir está fora do ar.";
                    op.CompleteStep(step, now, "membro isolado e agente no ar");
                    return null;
                }
                var fencing = op.FencingMethod is { } m ? new FencingProof(g.PrimaryMemberId, m, true, g.Generation, op.RequestedAt) : null;
                var check = await CheckAsync(g, target, op.Kind == FailoverKind.PlannedSwitchover, op.Approval, fencing, now, ct, automatic: op.IsAutomatic);
                if (check.Reasons.Count > 0) return "Condições não atendidas: " + string.Join(", ", check.Reasons.Select(Describe));
                op.CompleteStep(step, now, $"quórum {check.Quorum.Votes}/{check.Quorum.Required}, réplica íntegra, "
                    + (op.IsAutomatic ? "política de failover automático" : $"aprovação de {op.ApprovedByName}"));
                return null;
            }
            case FailoverStepType.FencePrimary:
            {
                if (op.Kind == FailoverKind.Failover)
                {
                    op.CompleteStep(step, now, $"{op.FencingMethod}: {op.FencingEvidence}");
                    return null;
                }
                var primary = g.Members.Single(x => x.Id == g.PrimaryMemberId);
                FenceCommandPayload payload;
                if (target.AgentEndpoint is { } endpoint)
                {
                    var agent = (await servers.GetAsync(target.ServerId, ct))?.Agent;
                    if (agent is not { IsRevoked: false, CertificateThumbprint: { } thumb })
                        return "O agente do alvo não tem certificado mTLS vigente para o envio direto.";
                    payload = new FenceCommandPayload(dbs, target.ShippingPath ?? "", new ShippingTarget(target.ServerId, target.ShippingPath, endpoint, agent.Id, thumb),
                        g.Id, g.Generation);
                }
                else payload = new FenceCommandPayload(dbs, target.ShippingPath ?? throw new DomainException("O alvo não tem pasta de entrega."));
                var cmd = await EnsureCommandAsync(op, step, primary.ServerId, AgentCommandType.FenceServer, payload, now, ct);
                return Follow(op, step, cmd, now, r => r);
            }
            case FailoverStepType.ApplyRemainingLogs:
            {
                IReadOnlyDictionary<string, string>? required = null;
                if (op.Kind == FailoverKind.PlannedSwitchover)
                    required = JsonSerializer.Deserialize<Dictionary<string, string>>(op.Steps.Single(s => s.Type == FailoverStepType.FencePrimary).Detail ?? "{}", Json);
                var cmd = await EnsureCommandAsync(op, step, target.ServerId, AgentCommandType.RestoreLog, new ApplyLogsPayload(dbs, required), now, ct);
                if (cmd.Status != AgentCommandStatus.Succeeded) return Follow(op, step, cmd, now, r => r);

                var points = JsonSerializer.Deserialize<Dictionary<string, ReplicaPoint>>(cmd.Result ?? "{}", Json) ?? [];
                var recovery = points.Values.Select(p => p.RecoveryPoint).Where(p => p is not null).DefaultIfEmpty(null).Min();
                var lastBackup = op.Kind == FailoverKind.PlannedSwitchover ? recovery
                    : await PrimaryLastBackupAsync(g, op.BaseGeneration, ct);
                op.RecordRecoveryPoint(recovery, lastBackup);
                op.CompleteStep(step, now, string.Join("; ", points.Select(p => $"{p.Key}: LSN {p.Value.Lsn}")));
                return null;
            }
            case FailoverStepType.PromoteReplica:
            {
                if (g.PrimaryMemberId != target.Id)
                {
                    // Geração primeiro (RF105): o BIM deixa de reconhecer o antigo primário antes do RECOVERY.
                    var validated = new FailoverValidationResult(true, [], g.Id, target.Id, op.BaseGeneration);
                    g.Promote(target.Id, validated, op.BaseGeneration, now, op.Kind == FailoverKind.PlannedSwitchover ? op.ShippingPath : null,
                        planned: op.Kind == FailoverKind.PlannedSwitchover);
                    await audit.RecordAsync(new AuditRecord("bim", "orchestrator", "failover.generation", $"sync-group/{g.Id}", "Success",
                        $"geracao={g.Generation} primario={target.ServerId}", now), ct);
                    await servers.SaveChangesAsync(ct);
                }
                var cmd = await EnsureCommandAsync(op, step, target.ServerId, AgentCommandType.PromoteReplica, new DatabasesPayload(dbs), now, ct);
                return Follow(op, step, cmd, now, r => $"RESTORE ... WITH RECOVERY: {r}");
            }
            case FailoverStepType.UpdateRouting when g.HasSqlRouting:
                return await ConfirmRoutesAsync(op, g, now, ct);
            case FailoverStepType.UpdateRouting:
                op.CompleteStep(step, now, $"endpoint de escrita: {g.WriteEndpoint ?? "(não configurado)"}");
                return null;
            case FailoverStepType.ValidateApplication:
            {
                var cmd = await EnsureCommandAsync(op, step, target.ServerId, AgentCommandType.ValidatePrimary, new DatabasesPayload(dbs), now, ct);
                return Follow(op, step, cmd, now, r => r);
            }
            case FailoverStepType.RecordResult:
                op.CompleteStep(step, now, op.Kind == FailoverKind.Rebuild
                    ? $"reconstrução concluída em {(int)(now - op.StartedAt!.Value).TotalSeconds} s"
                    : $"RTO {(int)(now - op.StartedAt!.Value).TotalSeconds} s, RPO {op.ObservedRpoSeconds?.ToString(CultureInfo.InvariantCulture) ?? "?"} s");
                return null;
            case FailoverStepType.PreserveFormerPrimary:
            {
                var cmd = await EnsureCommandAsync(op, step, target.ServerId, AgentCommandType.RebuildReplica, new DatabasesPayload(dbs), now, ct);
                return Follow(op, step, cmd, now, r => r);
            }
            case FailoverStepType.ReinitializeReplica:
            {
                g.Rebuild(target.Id, op.ShippingPath ?? "", now);
                var primary = g.Members.Single(x => x.Id == g.PrimaryMemberId);
                var primaryDbs = await databases.ListAsync(primary.ServerId, ct);
                var cmds = new List<AgentCommand>();
                foreach (var db in dbs)
                {
                    var instance = primaryDbs.FirstOrDefault(d => string.Equals(d.Name, db, StringComparison.OrdinalIgnoreCase))?.InstanceName;
                    cmds.Add(await EnsureCommandAsync(op, step, primary.ServerId, AgentCommandType.BackupFull, new { database = db, instance }, now, ct, suffix: db));
                }
                if (cmds.FirstOrDefault(c => c.Status is AgentCommandStatus.Failed or AgentCommandStatus.Expired or AgentCommandStatus.Cancelled) is { } bad)
                    return $"Backup completo no novo primário falhou: {bad.ErrorMessage ?? bad.Status.ToString()}";
                if (cmds.All(c => c.Status == AgentCommandStatus.Succeeded))
                    op.CompleteStep(step, now, "membro volta como secundário; backup completo enviado pelo novo primário");
                return null;
            }
            case FailoverStepType.ValidateSynchronization:
            {
                var started = op.Steps.Single(s => s.Type == step).StartedAt ?? now;
                var states = (await sync.ListStatesAsync(g.Id, ct)).Where(s => s.MemberId == target.Id && s.ReportedAt >= started).ToList();
                var ok = dbs.All(db => states.Any(s => string.Equals(s.DatabaseName, db, StringComparison.OrdinalIgnoreCase)
                    && s.RestoredLsn is not null && s.BlockReason is null && string.Equals(s.SqlState, "RESTORING", StringComparison.OrdinalIgnoreCase)));
                if (ok) { op.CompleteStep(step, now, "réplica restaurando, sem bloqueio"); return null; }
                if (now - started > ChainBreakGrace
                    && states.FirstOrDefault(s => ReplicaBlockReasons.BreaksChain(s.BlockReason)) is { } broken)
                    return $"Réplica {broken.DatabaseName} bloqueada: {broken.BlockReason}. Reconstrua de novo depois de corrigir a pasta de entrada.";
                return now - started > SynchronizationTimeout ? "A réplica não começou a restaurar em 30 minutos." : null;
            }
            default:
                return $"Etapa desconhecida: {step}";
        }
    }

    private static string? Follow(FailoverExecution op, FailoverStepType step, AgentCommand cmd, DateTimeOffset now, Func<string, string> detail)
    {
        switch (cmd.Status)
        {
            case AgentCommandStatus.Succeeded:
                op.CompleteStep(step, now, detail(cmd.Result ?? ""));
                return null;
            case AgentCommandStatus.Failed or AgentCommandStatus.Expired or AgentCommandStatus.Cancelled:
                return cmd.ErrorMessage ?? $"Comando {cmd.CommandType} {cmd.Status}.";
            default:
                return null; // aguardando o agente
        }
    }

    private async Task<AgentCommand> EnsureCommandAsync(FailoverExecution op, FailoverStepType step, Guid serverId, AgentCommandType type, object payload,
        DateTimeOffset now, CancellationToken ct, string? suffix = null)
    {
        var server = await servers.GetAsync(serverId, ct);
        if (server?.Agent is not { IsRevoked: false } agent) throw new DomainException("O servidor não tem agente ativo.");
        var key = $"failover:{op.Id:N}:{step}:{op.Attempt(step)}{(suffix is null ? "" : ":" + suffix)}";
        if (await commands.FindByIdempotencyKeyAsync(agent.Id, key, ct) is { } existing) return existing;
        var cmd = AgentCommand.Create(agent.Id, type, JsonSerializer.Serialize(payload, Json), key, op.Id, now, CommandTtl,
            approvalId: type.IsCritical() ? op.Id : null, priority: 10, requestedBy: op.RequestedBy, requestedByName: op.RequestedByName,
            target: $"failover/{op.Id}");
        await commands.AddAsync(cmd, ct);
        await servers.SaveChangesAsync(ct);
        return cmd;
    }

    // ---- Verificações ----

    private sealed record Check(IReadOnlyList<string> Reasons, QuorumDto Quorum, DateTimeOffset? RecoveryPoint, DateTimeOffset? PrimaryLastBackupAt)
    {
        public FailoverValidationDto ToDto(long generation, bool ignoreApprovalAndFencing)
        {
            var reasons = ignoreApprovalAndFencing
                ? Reasons.Where(r => r is not (nameof(FailoverBlockReason.ApprovalMissing) or nameof(FailoverBlockReason.FencingNotConfirmed))).ToList()
                : Reasons.ToList();
            int? loss = RecoveryPoint is { } rp && PrimaryLastBackupAt is { } lb ? (int)Math.Max(0, (lb - rp).TotalSeconds) : null;
            return new FailoverValidationDto(reasons.Count == 0, reasons.Select(Describe).ToList(), generation, RecoveryPoint, PrimaryLastBackupAt, loss, Quorum);
        }
    }

    private async Task<Check> CheckAsync(ReplicationGroup g, ReplicationMember target, bool planned, FailoverApproval? approval, FencingProof? fencing,
        DateTimeOffset now, CancellationToken ct, bool automatic = false)
    {
        var (decision, quorumDto) = await QuorumAsync(g, now, ct);
        var states = (await sync.ListStatesAsync(g.Id, ct)).Where(s => s.MemberId == target.Id).ToList();
        var replicaStates = g.Databases.Select(db => states.FirstOrDefault(s => string.Equals(s.DatabaseName, db, StringComparison.OrdinalIgnoreCase))).ToList();
        var chainIntact = target.Role == MemberRole.Secondary && replicaStates.All(s => s is { RestoredLsn: not null, BlockReason: null }
            && string.Equals(s.SqlState, "RESTORING", StringComparison.OrdinalIgnoreCase)
            && ReplicaHealth.Evaluate(g, s, now).State is not (SynchronizationState.Disconnected or SynchronizationState.Failed));

        var result = FailoverValidator.Validate(new FailoverRequest(g, target.Id, chainIntact, decision, fencing, approval, automatic, now, planned));
        var reasons = result.Reasons.Select(r => r.ToString()).ToList();
        if (await failovers.HasActiveAsync(g.Id, ct) && approval is null && !automatic) reasons.Add(nameof(FailoverBlockReason.GroupBusy));
        if (!await AgentOnlineAsync(target.ServerId, now, ct)) reasons.Add("TargetAgentOffline");
        if (planned)
        {
            var primary = g.Members.Single(m => m.Id == g.PrimaryMemberId);
            if (!await AgentOnlineAsync(primary.ServerId, now, ct) || decision.Votes > 0 && quorumDto.Voters.Any(v => v.Kind == "Bim" && v.PrimaryUnavailable == true))
                reasons.Add("PrimaryOffline");
        }
        reasons.AddRange(await RoutingReasonsAsync(g, target, planned, now, ct));

        var recovery = replicaStates.All(s => s?.RestoredLsn is not null) ? replicaStates.Min(s => s!.LastRestoredBackupFinishedAt) : null;
        return new Check(reasons.Distinct().ToList(), quorumDto, recovery, await PrimaryLastBackupAsync(g, g.Generation, ct));
    }

    private async Task<bool> AgentOnlineAsync(Guid serverId, DateTimeOffset now, CancellationToken ct)
        => await servers.GetAsync(serverId, ct) is { Agent.IsRevoked: false, LastHeartbeatAt: { } hb } && now - hb <= HeartbeatStale;

    /// <summary>Fim do último backup que o primário (da geração base) reportou para os bancos do grupo.</summary>
    private async Task<DateTimeOffset?> PrimaryLastBackupAsync(ReplicationGroup g, long generation, CancellationToken ct)
    {
        var primary = g.Generation == generation ? g.Members.Single(m => m.Id == g.PrimaryMemberId)
            : g.Members.FirstOrDefault(m => m.Role == MemberRole.Fenced) ?? g.Members.Single(m => m.Id == g.PrimaryMemberId);
        DateTimeOffset? last = null;
        foreach (var db in (await databases.ListAsync(primary.ServerId, ct)).Where(d => g.Databases.Contains(d.Name, StringComparer.OrdinalIgnoreCase)))
            foreach (var b in await databases.ListBackupsAsync(db.Id, 5, ct))
                if (b.Status != BackupRecordStatus.Failed && (last is null || b.FinishedAt > last)) last = b.FinishedAt;
        return last;
    }

    public static string Describe(string reason) => reason switch
    {
        nameof(FailoverBlockReason.GroupBusy) => "já existe uma operação em andamento no grupo",
        nameof(FailoverBlockReason.TargetNotSecondary) => "o alvo não é secundário do grupo",
        nameof(FailoverBlockReason.ReplicaChainBroken) => "a réplica do alvo não está íntegra (bloqueada, desconectada ou sem restauração)",
        nameof(FailoverBlockReason.QuorumNotReached) => "sem quórum confirmando a queda do primário",
        nameof(FailoverBlockReason.FencingNotConfirmed) => "isolamento do primário não confirmado",
        nameof(FailoverBlockReason.FencingMethodNotAccepted) => "método de isolamento não aceito",
        nameof(FailoverBlockReason.ApprovalMissing) => "falta aprovação",
        nameof(FailoverBlockReason.ApprovalExpired) => "a aprovação venceu",
        nameof(FailoverBlockReason.ApprovalForAnotherGeneration) => "a aprovação é de outra geração",
        nameof(FailoverBlockReason.ApproverNotAuthorized) => "aprovador sem perfil",
        "TargetAgentOffline" => "o agente do alvo está fora do ar",
        "PrimaryOffline" => "troca planejada exige o primário no ar",
        RoutingNotReady => FailoverRehearsal.Describe(RoutingNotReady),
        RoutingTargetWithoutEndpoint => FailoverRehearsal.Describe(RoutingTargetWithoutEndpoint),
        nameof(FailoverBlockReason.AutomaticFailoverDisabled) => "failover automático desligado no grupo",
        "NoWitness" => "o automático exige ao menos uma testemunha",
        "GroupPaused" => "o grupo está pausado",
        "PrimaryInMaintenance" => "o servidor primário está em manutenção",
        "Cooldown" => "houve failover há pouco (intervalo mínimo)",
        "NoEligibleReplica" => "nenhuma réplica íntegra, com agente no ar e dentro da perda máxima aceita",
        _ => reason
    };

    // ---- Projeção ----

    private async Task<FailoverDto> ToDtoAsync(FailoverExecution op, CancellationToken ct)
    {
        var g = await sync.GetGroupAsync(op.ReplicationGroupId, ct);
        var target = g?.Members.FirstOrDefault(m => m.Id == op.TargetMemberId);
        var targetName = target is null ? "" : (await servers.GetAsync(target.ServerId, ct))?.Name ?? "";
        return new FailoverDto(op.Id, op.Kind.ToString(), op.ReplicationGroupId, g?.Name ?? "", target?.ServerId ?? Guid.Empty, targetName,
            op.Status.ToString(), op.BaseGeneration, op.RequestedByName, op.RequestedAt, op.FencingMethod?.ToString(), op.FencingEvidence, op.ShippingPath,
            op.ApprovedByName, op.ApprovedAt, op.ApprovalExpiresAt, op.StartedAt, op.FinishedAt, op.RecoveryPoint, op.ObservedRpoSeconds,
            op.ObservedRto is { } rto ? (int)rto.TotalSeconds : null, op.NextStep?.ToString(),
            op.Steps.Select(s => new FailoverStepDto(s.Type.ToString(), s.Status.ToString(), s.Attempts, s.StartedAt, s.FinishedAt, s.Detail, s.Error)).ToList(),
            op.IsAutomatic, op.IsSelfApproved, op.IsAutomatic ? null : op.RequestedBy);
    }

    private async Task<ReplicationGroup> GroupAsync(Guid id, CancellationToken ct)
        => await sync.GetGroupAsync(id, ct) ?? throw new NotFoundException("Grupo não encontrado.");

    private async Task<FailoverExecution> OperationAsync(Guid id, CancellationToken ct)
        => await failovers.GetAsync(id, ct) ?? throw new NotFoundException("Operação de failover não encontrada.");
}
