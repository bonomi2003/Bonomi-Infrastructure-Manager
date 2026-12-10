using Bonomi.BIM.Application.Retention;
using Bonomi.BIM.Domain.Servers;
using Bonomi.BIM.UnitTests.Application;

namespace Bonomi.BIM.UnitTests.Retention;

public class MetricRollupTests
{
    private static readonly Guid S1 = Guid.NewGuid(), S2 = Guid.NewGuid();
    private static readonly DateTimeOffset H = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

    private static ServerMetricSample Sample(Guid server, DateTimeOffset at, double cpu, double mem = 50, double disk = 60)
        => new(Guid.NewGuid(), server, at, cpu, mem, disk, 0, 0);

    [Fact]
    public void Groups_by_server_and_hour_with_average_and_max()
    {
        var rollups = MetricRollup.Aggregate([
            Sample(S1, H.AddMinutes(1), 10, 40, 70), Sample(S1, H.AddMinutes(59), 30, 60, 72), Sample(S1, H.AddHours(1), 90),
            Sample(S2, H.AddMinutes(5), 50),
        ]).OrderBy(r => r.ServerId == S1 ? 0 : 1).ThenBy(r => r.Hour).ToList();

        Assert.Equal(3, rollups.Count);
        var first = rollups[0];
        Assert.Equal((S1, H, 2), (first.ServerId, first.Hour, first.Samples));
        Assert.Equal(20, first.CpuAvg);
        Assert.Equal(30, first.CpuMax);
        Assert.Equal(50, first.MemoryAvg);
        Assert.Equal(60, first.MemoryMax);
        Assert.Equal(72, first.DiskMax);
        Assert.Equal(H.AddHours(1), rollups[1].Hour);
        Assert.Equal(S2, rollups[2].ServerId);
    }

    [Fact]
    public void Hour_truncation_uses_utc()
    {
        var local = new DateTimeOffset(2026, 12, 10, 7, 30, 0, TimeSpan.FromHours(-3)); // 10:30 UTC
        Assert.Equal(H, Assert.Single(MetricRollup.Aggregate([Sample(S1, local, 1)])).Hour);
    }
}

public class RetentionServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 20, 0, TimeSpan.Zero);
    private static readonly Guid S1 = Guid.NewGuid();

    private static ServerMetricSample Sample(DateTimeOffset at, double cpu = 10) => new(Guid.NewGuid(), S1, at, cpu, 20, 30, 0, 0);

    [Fact]
    public void Options_cannot_go_below_the_targets_of_section_23()
    {
        Assert.Throws<ArgumentException>(() => new RetentionOptions { DetailedMetricsDays = 29 }.Validate());
        Assert.Throws<ArgumentException>(() => new RetentionOptions { ConsolidatedMetricsDays = 364 }.Validate());
        Assert.Throws<ArgumentException>(() => new RetentionOptions { OperationsDays = 0 }.Validate());
        Assert.Throws<ArgumentException>(() => new RetentionOptions { HealthCheckDays = 0 }.Validate());
        Assert.Throws<ArgumentException>(() => new RetentionOptions { HealthCheckDays = 91 }.Validate());
        Assert.Equal(7, new RetentionOptions().HealthCheckDays);
        new RetentionOptions().Validate();
    }

    [Fact]
    public async Task Consolidates_complete_hours_before_deleting_detailed_samples()
    {
        var repo = new InMemoryRetentionRepository();
        repo.Samples.AddRange([
            Sample(Now.AddDays(-31).AddMinutes(-10), 80), Sample(Now.AddDays(-31), 40), // hora antiga, ainda não consolidada
            Sample(Now.AddHours(-1).AddMinutes(-20), 10), Sample(Now.AddHours(-1), 30),   // 11:00 completa
            Sample(Now.AddMinutes(-1), 99),                                               // hora corrente: não consolida
        ]);
        var svc = new RetentionService(repo, new FakeClock(Now), new RetentionOptions());

        var result = await svc.RunAsync(default);

        Assert.Equal(3, repo.Samples.Count);
        Assert.DoesNotContain(repo.Samples, s => s.CollectedAt < Now.AddDays(-30));
        Assert.Contains(repo.Rollups, r => r.Hour == new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero) && r.CpuMax == 80 && r.Samples == 2);
        var h11 = Assert.Single(repo.Rollups, r => r.Hour == new DateTimeOffset(2026, 12, 10, 11, 0, 0, TimeSpan.Zero));
        Assert.Equal(20, h11.CpuAvg);
        Assert.DoesNotContain(repo.Rollups, r => r.Hour == new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        Assert.Equal(2, result.DetailedMetricsDeleted);
    }

    [Fact]
    public async Task Late_samples_recompute_recent_hours_without_duplicates()
    {
        var repo = new InMemoryRetentionRepository();
        var svc = new RetentionService(repo, new FakeClock(Now), new RetentionOptions());
        repo.Samples.Add(Sample(Now.AddHours(-1), 10));
        await svc.RunAsync(default);
        repo.Samples.Add(Sample(Now.AddHours(-1).AddMinutes(5), 50)); // chegou atrasado (fila local do agente)
        await svc.RunAsync(default);

        var h11 = Assert.Single(repo.Rollups);
        Assert.Equal(2, h11.Samples);
        Assert.Equal(50, h11.CpuMax);
    }

    [Fact]
    public async Task Deletes_old_rollups_and_operations_but_never_audit()
    {
        var repo = new InMemoryRetentionRepository();
        repo.Rollups.Add(new ServerMetricHourly(S1, Now.AddDays(-366), 1, 1, 1, 1, 1, 1, 1));
        repo.Rollups.Add(new ServerMetricHourly(S1, Now.AddDays(-364), 1, 1, 1, 1, 1, 1, 1));
        var svc = new RetentionService(repo, new FakeClock(Now), new RetentionOptions());

        var result = await svc.RunAsync(default);

        Assert.Single(repo.Rollups);
        Assert.Equal(1, result.ConsolidatedMetricsDeleted);
        Assert.Equal(Now.AddDays(-90), repo.OperationsCutoff);
        Assert.False(repo.AuditTouched);
    }
}

internal sealed class InMemoryRetentionRepository : IRetentionRepository
{
    public List<ServerMetricSample> Samples { get; } = new();
    public List<ServerMetricHourly> Rollups { get; } = new();
    public DateTimeOffset? OperationsCutoff { get; private set; }
    public bool AuditTouched => false;

    public Task<DateTimeOffset?> GetLatestRollupHourAsync(CancellationToken ct)
        => Task.FromResult(Rollups.Count == 0 ? (DateTimeOffset?)null : Rollups.Max(r => r.Hour));
    public Task<DateTimeOffset?> GetOldestSampleAsync(CancellationToken ct)
        => Task.FromResult(Samples.Count == 0 ? (DateTimeOffset?)null : Samples.Min(s => s.CollectedAt));
    public Task<IReadOnlyList<ServerMetricSample>> ListSamplesAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ServerMetricSample>>(Samples.Where(s => s.CollectedAt >= from && s.CollectedAt < to).ToList());
    public Task UpsertRollupsAsync(IReadOnlyList<ServerMetricHourly> rollups, CancellationToken ct)
    {
        foreach (var r in rollups)
        {
            Rollups.RemoveAll(x => x.ServerId == r.ServerId && x.Hour == r.Hour);
            Rollups.Add(r);
        }
        return Task.CompletedTask;
    }
    public Task<int> DeleteSamplesBeforeAsync(DateTimeOffset before, CancellationToken ct) => Task.FromResult(Samples.RemoveAll(s => s.CollectedAt < before));
    public Task<int> DeleteRollupsBeforeAsync(DateTimeOffset before, CancellationToken ct) => Task.FromResult(Rollups.RemoveAll(r => r.Hour < before));
    public Task<int> DeleteOperationsBeforeAsync(DateTimeOffset before, CancellationToken ct) { OperationsCutoff = before; return Task.FromResult(0); }
}
