namespace Bonomi.BIM.Domain.Applications;

/// <summary>Uma checagem (RF117–RF119). CertificateExpiresAt só em HTTPS.</summary>
public sealed record HealthCheckResult(DateTimeOffset At, bool Up, int? StatusCode, int DurationMs, string? Error, DateTimeOffset? CertificateExpiresAt);

public sealed record HealthEndpointSettings(int SlowMs);

public sealed record EndpointStatus(EndpointHealth Health, int ConsecutiveFailures, int? LastDurationMs, string? LastError, DateTimeOffset? LastCheckAt,
    DateTimeOffset? CertificateExpiresAt);

/// <summary>Período de indisponibilidade (RF121). EndedAt nulo: ainda fora do ar.</summary>
public sealed record OutageRecord(DateTimeOffset StartedAt, DateTimeOffset? EndedAt, string? LastError)
{
    public TimeSpan DurationUntil(DateTimeOffset now) => (EndedAt ?? now) - StartedAt;
}

public sealed record AvailabilityReport(TimeSpan Observed, TimeSpan Down)
{
    public double? PercentOrNull => Observed <= TimeSpan.Zero ? null : Math.Round(100 * (1 - Down / Observed), 2);
    public double Percent => PercentOrNull ?? 100;
}

public static class HealthEvaluator
{
    /// <summary>Checagens lentas seguidas para considerar degradação (RF125).</summary>
    public const int SlowSamples = 3;

    /// <param name="results">em ordem cronológica.</param>
    public static EndpointStatus Evaluate(IReadOnlyList<HealthCheckResult> results, HealthEndpointSettings settings, bool inMaintenance)
    {
        var last = results.Count > 0 ? results[^1] : null;
        var failures = 0;
        for (var i = results.Count - 1; i >= 0 && !results[i].Up; i--) failures++;
        var cert = results.LastOrDefault(r => r.CertificateExpiresAt is not null)?.CertificateExpiresAt;

        var health = inMaintenance ? EndpointHealth.Maintenance
            : last is null ? EndpointHealth.Unknown
            : !last.Up ? EndpointHealth.Down
            : results.Count >= SlowSamples && results.TakeLast(SlowSamples).All(r => r.Up && r.DurationMs > settings.SlowMs) ? EndpointHealth.Degraded
            : EndpointHealth.Healthy;
        return new EndpointStatus(health, failures, last?.DurationMs, last?.Up == false ? last.Error : null, last?.At, cert);
    }

    /// <summary>Estado da aplicação: o pior entre live, ready e startup; dependencies só informa (seção 9).</summary>
    public static EndpointHealth Combine(IEnumerable<(EndpointKind Kind, EndpointHealth Health)> endpoints)
    {
        var relevant = endpoints.Where(e => e.Kind != EndpointKind.Dependencies).Select(e => e.Health).ToList();
        if (relevant.Count == 0) return EndpointHealth.Unknown;
        if (relevant.All(h => h == EndpointHealth.Maintenance)) return EndpointHealth.Maintenance;
        int Rank(EndpointHealth h) => h switch { EndpointHealth.Down => 4, EndpointHealth.Degraded => 3, EndpointHealth.Unknown => 2, EndpointHealth.Healthy => 1, _ => 0 };
        return relevant.MaxBy(Rank);
    }

    public static IReadOnlyList<OutageRecord> Outages(IReadOnlyList<HealthCheckResult> results)
    {
        var list = new List<OutageRecord>();
        DateTimeOffset? start = null;
        string? error = null;
        foreach (var r in results)
        {
            if (!r.Up) { start ??= r.At; error = r.Error; }
            else if (start is not null) { list.Add(new OutageRecord(start.Value, r.At, error)); start = null; }
        }
        if (start is not null) list.Add(new OutageRecord(start.Value, null, error));
        return list;
    }

    /// <summary>Cada checagem vale até a próxima (a última, até <paramref name="to"/>). Manutenção não conta (RF124).</summary>
    public static AvailabilityReport Availability(IReadOnlyList<HealthCheckResult> results, IEnumerable<MaintenanceWindow> maintenance,
        DateTimeOffset from, DateTimeOffset to)
    {
        var windows = maintenance.ToList();
        var observed = TimeSpan.Zero;
        var down = TimeSpan.Zero;
        for (var i = 0; i < results.Count; i++)
        {
            var start = results[i].At < from ? from : results[i].At;
            var end = i + 1 < results.Count ? results[i + 1].At : to;
            if (end > to) end = to;
            if (end <= start) continue;
            var span = end - start - Overlap(windows, start, end);
            observed += span;
            if (!results[i].Up) down += span;
        }
        return new AvailabilityReport(observed, down);
    }

    private static TimeSpan Overlap(List<MaintenanceWindow> windows, DateTimeOffset start, DateTimeOffset end)
    {
        var total = TimeSpan.Zero;
        foreach (var w in windows)
        {
            var s = w.StartsAt > start ? w.StartsAt : start;
            var e = w.EndsAt < end ? w.EndsAt : end;
            if (e > s) total += e - s;
        }
        return total > end - start ? end - start : total;
    }
}
