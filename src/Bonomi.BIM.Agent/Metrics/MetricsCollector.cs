using System.Runtime.InteropServices;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Metrics;

public sealed record SystemSnapshot(string OperatingSystem, int CpuCount, long MemoryBytes, long StorageBytes, MetricsPayload Metrics);

public interface IMetricsCollector
{
    Task<SystemSnapshot> CollectAsync(CancellationToken ct);
}

/// <summary>Coleta CPU/RAM via /proc no Linux e via GetSystemTimes/GlobalMemoryStatusEx no Windows.</summary>
public sealed class SystemMetricsCollector : IMetricsCollector
{
    private CpuSample? _previousCpu;
    private WindowsCpuSample? _previousWindowsCpu;

    public async Task<SystemSnapshot> CollectAsync(CancellationToken ct)
    {
        double cpu = 0, mem = 0;
        long memTotal = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

        if (OperatingSystem.IsLinux())
        {
            var current = ProcParser.ParseCpu(await File.ReadAllTextAsync("/proc/stat", ct));
            if (_previousCpu is { } prev) cpu = ProcParser.CpuPercent(prev, current);
            _previousCpu = current;
            (memTotal, mem) = ProcParser.ParseMemory(await File.ReadAllTextAsync("/proc/meminfo", ct));
        }
        else if (OperatingSystem.IsWindows())
        {
            var current = WindowsNative.ReadCpu();
            if (_previousWindowsCpu is { } prev) cpu = WindowsCpuSample.CpuPercent(prev, current);
            _previousWindowsCpu = current;
            var (total, available) = WindowsNative.ReadMemory();
            memTotal = (long)total;
            mem = WindowsCpuSample.MemoryPercent(total, available);
        }

        var root = DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady && (d.Name == "/" || d.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase)));
        double disk = root is null ? 0 : Math.Round(100.0 * (root.TotalSize - root.AvailableFreeSpace) / root.TotalSize, 2);

        return new SystemSnapshot(RuntimeInformation.OSDescription, Environment.ProcessorCount, memTotal,
            root?.TotalSize ?? 0, new MetricsPayload(cpu, mem, disk, 0, 0, DateTimeOffset.UtcNow));
    }
}
