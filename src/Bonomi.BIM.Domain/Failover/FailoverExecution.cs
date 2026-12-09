namespace Bonomi.BIM.Domain.Failover;

public enum FailoverStepType
{
    ValidateConditions,
    FencePrimary,
    ApplyRemainingLogs,
    PromoteReplica,
    UpdateRouting,
    ValidateApplication,
    RecordResult
}

public enum FailoverStepStatus { Pending, Completed, Failed }

public enum FailoverExecutionStatus { Running, Blocked, Succeeded }

public sealed class FailoverStep
{
    private FailoverStep() { }

    internal FailoverStep(FailoverStepType type) => Type = type;

    public FailoverStepType Type { get; private set; }
    public FailoverStepStatus Status { get; internal set; }
    public DateTimeOffset? FinishedAt { get; internal set; }
    public string? Error { get; internal set; }
}

/// <summary>Execução de failover com etapas idempotentes e auditáveis (RF112, CT024).</summary>
public sealed class FailoverExecution
{
    private static readonly FailoverStepType[] Flow = Enum.GetValues<FailoverStepType>();
    private readonly List<FailoverStep> _steps = new();

    private FailoverExecution() { }

    public Guid Id { get; private set; }
    public Guid ReplicationGroupId { get; private set; }
    public Guid TargetMemberId { get; private set; }
    public long BaseGeneration { get; private set; }
    public Guid RequestedBy { get; private set; }
    public FailoverExecutionStatus Status { get; private set; }
    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }
    public IReadOnlyList<FailoverStep> Steps => _steps;

    public FailoverStepType? NextStep => _steps.FirstOrDefault(s => s.Status != FailoverStepStatus.Completed)?.Type;
    public bool IsPromotionDone => _steps.Any(s => s.Type == FailoverStepType.PromoteReplica && s.Status == FailoverStepStatus.Completed);
    public TimeSpan? ObservedRto => FinishedAt - StartedAt;

    public static FailoverExecution Start(Guid groupId, Guid targetMemberId, long baseGeneration, Guid requestedBy, DateTimeOffset now)
    {
        var e = new FailoverExecution
        {
            Id = Guid.CreateVersion7(now),
            ReplicationGroupId = groupId,
            TargetMemberId = targetMemberId,
            BaseGeneration = baseGeneration,
            RequestedBy = requestedBy,
            Status = FailoverExecutionStatus.Running,
            StartedAt = now
        };
        e._steps.AddRange(Flow.Select(t => new FailoverStep(t)));
        return e;
    }

    public void CompleteStep(FailoverStepType type, DateTimeOffset now)
    {
        var step = _steps.Single(s => s.Type == type);
        if (step.Status == FailoverStepStatus.Completed) return; // idempotente
        EnsureIsNext(type);

        step.Status = FailoverStepStatus.Completed;
        step.FinishedAt = now;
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
        step.FinishedAt = now;
        step.Error = error;
        Status = FailoverExecutionStatus.Blocked;
    }

    private void EnsureIsNext(FailoverStepType type)
    {
        if (Status != FailoverExecutionStatus.Running)
            throw new DomainException($"Execução de failover em estado {Status}.");
        if (NextStep != type)
            throw new DomainException($"Etapa fora de ordem: esperada {NextStep}, recebida {type}.");
    }
}
