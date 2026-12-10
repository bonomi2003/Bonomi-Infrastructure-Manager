namespace Bonomi.BIM.Domain.Failover;

/// <summary>Ensaio guardado para o histórico (SDD §26, D32). O resultado completo fica em JSON, como foi mostrado.</summary>
public sealed class FailoverRehearsalRecord
{
    private FailoverRehearsalRecord() { }

    public Guid Id { get; private set; }
    public Guid ReplicationGroupId { get; private set; }
    public Guid TargetServerId { get; private set; }
    public bool Planned { get; private set; }
    public bool Ready { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset At { get; private set; }
    public string ResultJson { get; private set; } = "{}";

    public static FailoverRehearsalRecord Create(Guid groupId, Guid targetServerId, bool planned, bool ready, string requestedBy, DateTimeOffset at, string resultJson)
        => new()
        {
            Id = Guid.CreateVersion7(at), ReplicationGroupId = groupId, TargetServerId = targetServerId, Planned = planned, Ready = ready,
            RequestedBy = requestedBy, At = at, ResultJson = resultJson,
        };
}
