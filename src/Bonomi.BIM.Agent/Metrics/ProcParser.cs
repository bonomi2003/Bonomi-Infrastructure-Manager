using System.Globalization;

namespace Bonomi.BIM.Agent.Metrics;

public readonly record struct CpuSample(ulong Idle, ulong Total);

/// <summary>Parsing puro de /proc/stat e /proc/meminfo (Linux).</summary>
public static class ProcParser
{
    public static CpuSample ParseCpu(string procStat)
    {
        var line = procStat.Split('\n').First(l => l.StartsWith("cpu ", StringComparison.Ordinal));
        var values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(v => ulong.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        // user nice system idle iowait irq softirq steal ...
        var idle = values[3] + (values.Length > 4 ? values[4] : 0);
        var total = values.Take(8).Aggregate(0UL, (a, v) => a + v);
        return new CpuSample(idle, total);
    }

    public static double CpuPercent(CpuSample previous, CpuSample current)
    {
        var total = current.Total - previous.Total;
        if (total == 0) return 0;
        var idle = current.Idle - previous.Idle;
        return Math.Round(100.0 * (total - idle) / total, 2);
    }

    public static (long TotalBytes, double UsedPercent) ParseMemory(string meminfo)
    {
        long Read(string key)
        {
            var line = meminfo.Split('\n').FirstOrDefault(l => l.StartsWith(key + ":", StringComparison.Ordinal));
            if (line is null) return 0;
            return long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) * 1024;
        }
        var total = Read("MemTotal");
        var available = Read("MemAvailable");
        return total == 0 ? (0, 0) : (total, Math.Round(100.0 * (total - available) / total, 2));
    }
}
