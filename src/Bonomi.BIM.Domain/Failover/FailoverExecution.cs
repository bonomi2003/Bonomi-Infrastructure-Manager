namespace Bonomi.BIM.Domain.Failover;

public enum FailoverKind { Failover, PlannedSwitchover, Rebuild }

public enum FailoverStepType
{
    ValidateConditions,
    FencePrimary,
    ApplyRemainingLogs,
    PromoteReplica,
    UpdateRouting,
    ValidateApplication,
    RecordResult,
    PreserveFormerPrimary,
    ReinitializeReplica,
    ValidateSynchronization
}

public enum FailoverStepStatus { Pending, Completed, Failed }

public enum FailoverExecutionStatus { AwaitingApproval, Running, Blocked, Succeeded, Cancelled }

/// <summary>Fencing declarado pelo operador no failover não planejado (SDD §16.3, D7).</summary>
public sealed record FencingDeclaration(FencingMethod Method, string Evidence)
{
    public const int MinEvidenceLength = 10;
}

public sealed class FailoverStep
{
    private FailoverStep() { }

    internal FailoverStep(FailoverStepType type, int order) { Type = type; Order = order; }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public FailoverStepType Type { get; private set; }
    public int Order { get; private set; }
    public FailoverStepStatus Status { get; internal set; }
    public int Attempts { get; internal set; }
    public DateTimeOffset? StartedAt { get; internal set; }
    public DateTimeOffset? FinishedAt { get; internal set; }
    public string? Detail { get; internal set; }
    public string? Error { get; internal set; }
}

/// <summary>
/// Operação crítica de failover, troca planejada ou reconstrução (SDD §16): pedido → aprovação de outra pessoa →
/// execução por etapas idempotentes e auditáveis (RF103, RF112, CT024).
/// </summary>
public sealed class FailoverExecution
{
    public static readonly TimeSpan ApprovalValidity = TimeSpan.FromMinutes(15);

    private static readonly FailoverStepType[] SwitchFlow =
    [
        FailoverStepType.ValidateConditions, FailoverStepType.FencePrimary, FailoverStepType.ApplyRemainingLogs,
        FailoverStepType.PromoteReplica, FailoverStepType.UpdateRouting, FailoverStepType.ValidateApplication, FailoverStepType.RecordResult
    ];

    private static readonly FailoverStepType[] RebuildFlow =
    [
        FailoverStepType.ValidateConditions, FailoverStepType.PreserveFormerPrimary, FailoverStepType.ReinitializeReplica,
        FailoverStepType.ValidateSynchronization, FailoverStepType.RecordResult
    ];

    private readonly List<FailoverStep> _steps = new();

    private FailoverExecution() { }

    public Guid Id { get; private set; }
    public FailoverKind Kind { get; private set; }
    public Guid ReplicationGroupId { get; private set; }
    /// <summary>Failover/troca: membro a promover. Reconstrução: membro isolado a reconstruir.</summary>
    public Guid TargetMemberId { get; private set; }
    public long BaseGeneration { get; private set; }
    public Guid RequestedBy { get; private set; }
    public string RequestedByName { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public FencingMethod? FencingMethod { get; private set; }
    public string? FencingEvidence { get; private set; }
    /// <summary>Disparada pela política de failover automático (SDD §22), sem aprovação humana.</summary>
    public bool IsAutomatic { get; private set; }
    /// <summary>Pasta de entrada do servidor que vira secundário (troca planejada e reconstrução).</summary>
    public string? ShippingPath { get; private set; }
    public Guid? ApprovedBy { get; private set; }
    public string? ApprovedByName { get; private set; }
    public AccessRole? ApproverRole { get; private set; }
    public DateTimeOffset? ApprovedAt { get; private set; }
    public FailoverExecutionStatus Status { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }
    public DateTimeOffset? RecoveryPoint { get; private set; }
    public DateTimeOffset? PrimaryLastBackupAt { get; private set; }
    public IReadOnlyList<FailoverStep> Steps => _steps.OrderBy(s => s.Order).ToList();

    public FailoverStepType? NextStep => Steps.FirstOrDefault(s => s.Status != FailoverStepStatus.Completed)?.Type;
    public bool IsPromotionDone => _steps.Any(s => s.Type == FailoverStepType.PromoteReplica && s.Status == FailoverStepStatus.Completed);
    public bool IsActive => Status is FailoverExecutionStatus.AwaitingApproval or FailoverExecutionStatus.Running or FailoverExecutionStatus.Blocked;
    public TimeSpan? ObservedRto => FinishedAt - StartedAt;
    public int? ObservedRpoSeconds => Kind == FailoverKind.Rebuild || RecoveryPoint is null || PrimaryLastBackupAt is null ? null
        : (int)Math.Max(0, (PrimaryLastBackupAt.Value - RecoveryPoint.Value).TotalSeconds);
    public DateTimeOffset? ApprovalExpiresAt => ApprovedAt + ApprovalValidity;

    /// <summary>Aprovação no formato do <see cref="FailoverValidator"/>.</summary>
    public FailoverApproval? Approval => ApprovedBy is { } by && ApproverRole is { } role && ApprovedAt is { } at
        ? new FailoverApproval(by, role, at, at + ApprovalValidity, BaseGeneration) : null;

    public static FailoverExecution Request(FailoverKind kind, Guid groupId, Guid targetMemberId, long baseGeneration, Guid requestedBy,
        string requestedByName, DateTimeOffset now, FencingDeclaration? fencing, string? shippingPath, bool directShipping = false)
    {
        if (kind == FailoverKind.Failover)
        {
            if (fencing is null) throw new DomainException("Failover não planejado exige a declaração de isolamento do primário (fencing).");
            if (!FencingProof.IsAccepted(fencing.Method) || fencing.Method == Failover.FencingMethod.TailLogBackupNoRecovery)
                throw new DomainException($"Método de isolamento {fencing.Method} não é aceito: heartbeat, DNS ou lock não impedem gravações.");
            if (string.IsNullOrWhiteSpace(fencing.Evidence) || fencing.Evidence.Trim().Length < FencingDeclaration.MinEvidenceLength)
                throw new DomainException("Descreva a evidência do isolamento (mínimo de 10 caracteres).");
        }
        else if (string.IsNullOrWhiteSpace(shippingPath) && !directShipping)
        {
            throw new DomainException("Informe a pasta de entrega do servidor que passa a ser secundário.");
        }
        if (shippingPath?.Trim().Length > Replication.ReplicationGroup.MaxPathLength) throw new DomainException("Pasta de entrega muito longa.");

        var e = new FailoverExecution
        {
            Id = Guid.CreateVersion7(now),
            Kind = kind,
            ReplicationGroupId = groupId,
            TargetMemberId = targetMemberId,
            BaseGeneration = baseGeneration,
            RequestedBy = requestedBy,
            RequestedByName = requestedByName,
            RequestedAt = now,
            FencingMethod = kind == FailoverKind.Failover ? fencing!.Method : null,
            FencingEvidence = kind == FailoverKind.Failover ? Clip(fencing!.Evidence.Trim(), 1000) : null,
            ShippingPath = kind == FailoverKind.Failover || string.IsNullOrWhiteSpace(shippingPath) ? null : shippingPath.Trim(),
            Status = FailoverExecutionStatus.AwaitingApproval
        };
        var flow = kind == FailoverKind.Rebuild ? RebuildFlow : SwitchFlow;
        e._steps.AddRange(flow.Select((t, i) => new FailoverStep(t, i)));
        return e;
    }

    /// <summary>
    /// Failover automático (SDD §22.4): a política ligada é a pré-aprovação; começa já em execução, com fencing
    /// LeaseSelfFence e a evidência gerada pelo decisor.
    /// </summary>
    public static FailoverExecution StartAutomatic(Guid groupId, Guid targetMemberId, long baseGeneration, string evidence, DateTimeOffset now)
    {
        var e = new FailoverExecution
        {
            Id = Guid.CreateVersion7(now),
            Kind = FailoverKind.Failover,
            ReplicationGroupId = groupId,
            TargetMemberId = targetMemberId,
            BaseGeneration = baseGeneration,
            RequestedBy = Guid.Empty,
            RequestedByName = AutomaticActor,
            RequestedAt = now,
            FencingMethod = Failover.FencingMethod.LeaseSelfFence,
            FencingEvidence = Clip(string.IsNullOrWhiteSpace(evidence) ? "decisão automática" : evidence.Trim(), 1000),
            IsAutomatic = true,
            Status = FailoverExecutionStatus.Running,
            StartedAt = now
        };
        e._steps.AddRange(SwitchFlow.Select((t, i) => new FailoverStep(t, i)));
        return e;
    }

    public const string AutomaticActor = "bim/automatico";

    /// <summary>Quem pediu também aprovou (modo operador único, SDD §39).</summary>
    public bool IsSelfApproved => ApprovedBy is { } by && by == RequestedBy;

    /// <summary>
    /// Quatro olhos: aprovador de perfil Approver ou SuperAdmin, diferente de quem pediu (RF103). A exceção é o modo operador
    /// único (SDD §39), em que o serviço já confirmou o MFA do solicitante.
    /// </summary>
    public void Approve(Guid approverId, string approverName, AccessRole role, DateTimeOffset now, bool singleOperatorConfirmed = false)
    {
        if (Status != FailoverExecutionStatus.AwaitingApproval) throw new DomainException($"Operação em estado {Status} não pode ser aprovada.");
        if (approverId == RequestedBy && !singleOperatorConfirmed) throw new DomainException("Quem pediu a operação não pode aprová-la.");
        if (role is not (AccessRole.Approver or AccessRole.SuperAdmin)) throw new DomainException("Só os perfis Approver ou SuperAdmin aprovam.");
        ApprovedBy = approverId;
        ApprovedByName = approverName;
        ApproverRole = role;
        ApprovedAt = now;
    }

    public void Begin(DateTimeOffset now)
    {
        if (Status != FailoverExecutionStatus.AwaitingApproval) throw new DomainException($"Operação em estado {Status}.");
        if (ApprovedAt is null) throw new DomainException("A operação ainda não foi aprovada.");
        if (now > ApprovalExpiresAt) throw new DomainException("A aprovação venceu. Peça uma nova.");
        Status = FailoverExecutionStatus.Running;
        StartedAt = now;
    }

    public void Cancel(DateTimeOffset now)
    {
        if (!IsActive) throw new DomainException($"Operação em estado {Status}.");
        if (IsPromotionDone || _steps.Any(s => s.Type == FailoverStepType.PreserveFormerPrimary && s.Status == FailoverStepStatus.Completed))
            throw new DomainException("Depois da etapa irreversível a operação só pode ser retomada.");
        if (Status == FailoverExecutionStatus.Running) throw new DomainException("Operação em execução; cancele depois que ela parar.");
        Status = FailoverExecutionStatus.Cancelled;
        FinishedAt = now;
    }

    public void Retry(DateTimeOffset now)
    {
        if (Status != FailoverExecutionStatus.Blocked) throw new DomainException("Só uma operação bloqueada pode ser retomada.");
        var failed = _steps.Single(s => s.Status == FailoverStepStatus.Failed);
        failed.Status = FailoverStepStatus.Pending;
        failed.Error = null;
        failed.StartedAt = null;
        Status = FailoverExecutionStatus.Running;
    }

    /// <summary>Quantas vezes a etapa já falhou e foi retomada (compõe a chave idempotente do comando).</summary>
    public int Attempt(FailoverStepType type) => _steps.Single(s => s.Type == type).Attempts;

    public void MarkStepStarted(FailoverStepType type, DateTimeOffset now)
    {
        EnsureIsNext(type);
        var step = _steps.Single(s => s.Type == type);
        step.StartedAt ??= now;
    }

    public void CompleteStep(FailoverStepType type, DateTimeOffset now, string? detail = null)
    {
        var step = _steps.Single(s => s.Type == type);
        if (step.Status == FailoverStepStatus.Completed) return; // idempotente (CT024)
        EnsureIsNext(type);

        step.Status = FailoverStepStatus.Completed;
        step.StartedAt ??= now;
        step.FinishedAt = now;
        step.Detail = Clip(detail, 1000);
        step.Error = null;
        if (NextStep is null)
        {
            Status = FailoverExecutionStatus.Succeeded;
            FinishedAt = now;
        }
    }

    public void FailStep(FailoverStepType type, string error, DateTimeOffset now)
    {
        EnsureIsNext(type);
        var step = _steps.Single(s => s.Type == type);
        step.Status = FailoverStepStatus.Failed;
        step.Attempts++;
        step.StartedAt ??= now;
        step.FinishedAt = now;
        step.Error = Clip(error, 1000);
        Status = FailoverExecutionStatus.Blocked;
    }

    /// <summary>RPO observado (RF114): último backup do primário conhecido − ponto alcançado pela réplica.</summary>
    public void RecordRecoveryPoint(DateTimeOffset? recoveryPoint, DateTimeOffset? primaryLastBackupAt)
    {
        RecoveryPoint = recoveryPoint;
        PrimaryLastBackupAt = primaryLastBackupAt;
    }

    private void EnsureIsNext(FailoverStepType type)
    {
        if (Status != FailoverExecutionStatus.Running)
            throw new DomainException($"Execução em estado {Status}.");
        if (NextStep != type)
            throw new DomainException($"Etapa fora de ordem: esperada {NextStep}, recebida {type}.");
    }

    private static string? Clip(string? v, int max) => v is null ? null : v.Length <= max ? v : v[..max];
}
