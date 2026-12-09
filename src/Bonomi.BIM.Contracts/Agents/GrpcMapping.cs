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
}
