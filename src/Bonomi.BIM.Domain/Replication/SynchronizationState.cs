namespace Bonomi.BIM.Domain.Replication;

/// <summary>Estados da sincronização (seção 7.4).</summary>
public enum SynchronizationState
{
    NotConfigured,
    Initializing,
    Synchronizing,
    Healthy,
    Delayed,
    Critical,
    Paused,
    Disconnected,
    FailoverInProgress,
    Rebuilding,
    Failed
}

public sealed record LagThresholds
{
    public LagThresholds(int WarningSeconds, int CriticalSeconds)
    {
        if (WarningSeconds <= 0) throw new DomainException("Limite de alerta deve ser positivo.");
        if (CriticalSeconds <= WarningSeconds) throw new DomainException("Limite crítico deve ser maior que o de alerta.");
        this.WarningSeconds = WarningSeconds;
        this.CriticalSeconds = CriticalSeconds;
    }

    public int WarningSeconds { get; }
    public int CriticalSeconds { get; }
}

public sealed record SynchronizationSnapshot(
    bool IsInitialized,
    bool IsPaused,
    bool FailoverInProgress,
    bool Rebuilding,
    bool SecondaryReachable,
    bool ChainIntact,
    bool HasUnrecoverableError,
    int PendingFiles,
    DateTimeOffset? LastRestoredLogFinishedAt);

public sealed record SynchronizationStatus(SynchronizationState State, int? LagSeconds, DateTimeOffset? RecoveryPoint);

public static class SynchronizationStateEvaluator
{
    public static SynchronizationStatus Evaluate(SynchronizationSnapshot s, LagThresholds limits, DateTimeOffset now)
    {
        int? lag = s.LastRestoredLogFinishedAt is { } at ? (int)Math.Max(0, (now - at).TotalSeconds) : null;

        var state = s switch
        {
            { FailoverInProgress: true } => SynchronizationState.FailoverInProgress,
            { Rebuilding: true } => SynchronizationState.Rebuilding,
            { IsPaused: true } => SynchronizationState.Paused,
            { HasUnrecoverableError: true } => SynchronizationState.Failed,
            { IsInitialized: false } => SynchronizationState.NotConfigured,
            { SecondaryReachable: false } => SynchronizationState.Disconnected,
            { ChainIntact: false } => SynchronizationState.Critical,
            _ when lag is null => SynchronizationState.Initializing,
            _ when lag > limits.CriticalSeconds => SynchronizationState.Critical,
            _ when lag > limits.WarningSeconds => SynchronizationState.Delayed,
            { PendingFiles: > 0 } => SynchronizationState.Synchronizing,
            _ => SynchronizationState.Healthy
        };

        return new SynchronizationStatus(state, lag, s.LastRestoredLogFinishedAt);
    }
}
