namespace Bonomi.BIM.Domain.Servers;

/// <summary>Métricas consolidadas por hora (seção 23: guardadas 365 dias; SDD §18.2).</summary>
public sealed record ServerMetricHourly(
    Guid ServerId,
    DateTimeOffset Hour,
    int Samples,
    double CpuAvg,
    double CpuMax,
    double MemoryAvg,
    double MemoryMax,
    double DiskAvg,
    double DiskMax);

public static class MetricRollup
{
    public static DateTimeOffset HourOf(DateTimeOffset at)
    {
        var u = at.ToUniversalTime();
        return new DateTimeOffset(u.Year, u.Month, u.Day, u.Hour, 0, 0, TimeSpan.Zero);
    }

    public static IEnumerable<ServerMetricHourly> Aggregate(IEnumerable<ServerMetricSample> samples) =>
        samples.GroupBy(s => (s.ServerId, Hour: HourOf(s.CollectedAt)))
            .Select(g => new ServerMetricHourly(g.Key.ServerId, g.Key.Hour, g.Count(),
                Math.Round(g.Average(s => s.CpuPercent), 2), g.Max(s => s.CpuPercent),
                Math.Round(g.Average(s => s.MemoryPercent), 2), g.Max(s => s.MemoryPercent),
                Math.Round(g.Average(s => s.DiskPercent), 2), g.Max(s => s.DiskPercent)));
}
