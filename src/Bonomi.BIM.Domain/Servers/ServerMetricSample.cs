namespace Bonomi.BIM.Domain.Servers;

/// <summary>Amostra de métricas de um servidor (RF016, RF021).</summary>
public sealed record ServerMetricSample(
    Guid Id,
    Guid ServerId,
    DateTimeOffset CollectedAt,
    double CpuPercent,
    double MemoryPercent,
    double DiskPercent,
    long NetworkInBytesPerSec,
    long NetworkOutBytesPerSec);
