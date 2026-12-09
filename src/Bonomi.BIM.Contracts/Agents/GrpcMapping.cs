using Bonomi.BIM.Contracts.Grpc;
using Google.Protobuf.WellKnownTypes;

namespace Bonomi.BIM.Contracts.Agents;

/// <summary>Conversão entre os DTOs de agente e as mensagens gRPC (mesmo contrato nos dois transportes).</summary>
public static class GrpcMapping
{
    public static HeartbeatMessage ToMessage(this HeartbeatRequest r)
    {
        var m = new HeartbeatMessage();
        if (r.OperatingSystem is not null) m.OperatingSystem = r.OperatingSystem;
        if (r.CpuCount is { } cpu) m.CpuCount = cpu;
        if (r.MemoryBytes is { } mem) m.MemoryBytes = mem;
        if (r.StorageBytes is { } sto) m.StorageBytes = sto;
        if (r.AgentVersion is not null) m.AgentVersion = r.AgentVersion;
        if (r.Metrics is { } x)
            m.Metrics = new MetricsMessage
            {
                CpuPercent = x.CpuPercent, MemoryPercent = x.MemoryPercent, DiskPercent = x.DiskPercent,
                NetworkInBytesPerSec = x.NetworkInBytesPerSec, NetworkOutBytesPerSec = x.NetworkOutBytesPerSec,
                CollectedAt = x.CollectedAt is { } at ? Timestamp.FromDateTimeOffset(at) : null
            };
        return m;
    }

    public static HeartbeatRequest ToRequest(this HeartbeatMessage m) => new(
        m.HasOperatingSystem ? m.OperatingSystem : null,
        m.HasCpuCount ? m.CpuCount : null,
        m.HasMemoryBytes ? m.MemoryBytes : null,
        m.HasStorageBytes ? m.StorageBytes : null,
        m.HasAgentVersion ? m.AgentVersion : null,
        m.Metrics is { } x
            ? new MetricsPayload(x.CpuPercent, x.MemoryPercent, x.DiskPercent, x.NetworkInBytesPerSec, x.NetworkOutBytesPerSec,
                x.CollectedAt?.ToDateTimeOffset())
            : null);

    public static ContainerInfo ToMessage(this ContainerReport r)
    {
        var m = new ContainerInfo
        {
            ContainerId = r.ContainerId, Name = r.Name ?? "", Image = r.Image ?? "", State = r.State ?? "", Status = r.Status ?? "",
            StartedAt = r.StartedAt is { } at ? Timestamp.FromDateTimeOffset(at) : null
        };
        if (r.CpuPercent is { } cpu) m.CpuPercent = cpu;
        if (r.MemoryBytes is { } mem) m.MemoryBytes = mem;
        return m;
    }

    public static ContainerReport ToReport(this ContainerInfo m) => new(
        m.ContainerId, m.Name, m.Image, m.State, m.Status, m.StartedAt?.ToDateTimeOffset(),
        m.HasCpuPercent ? m.CpuPercent : null, m.HasMemoryBytes ? m.MemoryBytes : null);

    public static AgentCommandMessage ToMessage(this AgentCommandEnvelope e) => new()
    {
        Id = e.Id.ToString(), Type = e.Type, Payload = e.Payload, IdempotencyKey = e.IdempotencyKey,
        ExpiresAt = Timestamp.FromDateTimeOffset(e.ExpiresAt)
    };

    public static AgentCommandEnvelope ToEnvelope(this AgentCommandMessage m)
        => new(Guid.Parse(m.Id), m.Type, m.Payload, m.IdempotencyKey, m.ExpiresAt.ToDateTimeOffset());

    public static CommandResult ToMessage(this AgentCommandResult r) => new()
    {
        CommandId = r.CommandId.ToString(), Succeeded = r.Succeeded, Result = r.Result ?? "", Error = r.Error ?? ""
    };

    public static AgentCommandResult ToResult(this CommandResult m)
        => new(Guid.TryParse(m.CommandId, out var id) ? id : Guid.Empty, m.Succeeded,
            string.IsNullOrEmpty(m.Result) ? null : m.Result, string.IsNullOrEmpty(m.Error) ? null : m.Error);
}
