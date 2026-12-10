using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.UnitTests.Databases;

/// <summary>Plano de restauração a ponto no tempo (RF074, SDD §20.2).</summary>
[Trait("Req", "RF074")]
public class PointInTimePlannerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 2, 0, 0, TimeSpan.Zero);
    private static readonly Guid Db = Guid.NewGuid();
    private static readonly Guid Fork = Guid.NewGuid();

    // Completo: CheckpointLsn = first. Diferencial: DatabaseBackupLsn = checkpoint da base.
    private static BackupRecord Make(BackupType type, decimal first, decimal last, int minutes, decimal dbBackupLsn = 0, Guid? fork = null, string? name = null)
        => BackupRecord.Succeeded(Db, Guid.NewGuid(), type, new BackupDetails(
            name ?? $"{type}_{last}", $"/b/{type}_{last}", 1000, new string('a', 64), first, last, first, dbBackupLsn, fork ?? Fork, fork ?? Fork,
            Guid.NewGuid(), T0.AddMinutes(minutes).AddSeconds(-5), T0.AddMinutes(minutes)), null, T0);

    private static BackupRecord Full(decimal first, decimal last, int minutes) => Make(BackupType.Full, first, last, minutes);
    private static BackupRecord Log(decimal first, decimal last, int minutes, Guid? fork = null) => Make(BackupType.TransactionLog, first, last, minutes, fork: fork);
    private static BackupRecord Diff(decimal first, decimal last, int minutes, decimal baseCheckpoint) => Make(BackupType.Differential, first, last, minutes, baseCheckpoint);

    private static IReadOnlyList<string> Names(PointInTimePlan p) => p.Files.Select(f => f.FileName).ToList();

    [Fact]
    public void Uses_the_newest_full_before_the_target_and_stops_at_the_log_that_contains_it()
    {
        var backups = new[] { Full(10, 20, 0), Log(15, 30, 1), Log(30, 40, 2), Full(40, 50, 3), Log(45, 60, 4), Log(60, 70, 5), Log(70, 80, 6) };

        var plan = PointInTimePlanner.Plan(backups, T0.AddMinutes(4.5));

        Assert.Equal(["Full_50", "TransactionLog_60", "TransactionLog_70"], Names(plan));
        Assert.Equal(T0.AddMinutes(4.5), plan.StopAt);
    }

    [Fact]
    public void Differential_of_the_same_base_shortens_the_log_queue()
    {
        var full = Full(10, 20, 0);
        var backups = new[] { full, Log(15, 30, 1), Log(30, 40, 2), Diff(35, 45, 3, baseCheckpoint: 10), Log(40, 50, 4), Log(50, 60, 5) };

        var plan = PointInTimePlanner.Plan(backups, T0.AddMinutes(4.5));

        Assert.Equal(["Full_20", "Differential_45", "TransactionLog_50", "TransactionLog_60"], Names(plan)); // sem os logs 30 e 40
    }

    [Fact]
    public void Differential_of_another_base_is_ignored()
    {
        var backups = new[] { Full(10, 20, 0), Diff(35, 45, 3, baseCheckpoint: 999), Log(15, 30, 1), Log(30, 50, 4) };
        Assert.Equal(["Full_20", "TransactionLog_30", "TransactionLog_50"], Names(PointInTimePlanner.Plan(backups, T0.AddMinutes(3.5))));
    }

    [Fact]
    public void Monthly_copy_only_full_can_be_the_base()
    {
        var backups = new[] { Full(10, 20, 0), Log(15, 30, 1), Make(BackupType.Monthly, 28, 35, 2), Log(30, 40, 3) };
        Assert.Equal(["Monthly_35", "TransactionLog_40"], Names(PointInTimePlanner.Plan(backups, T0.AddMinutes(2.5))));
    }

    [Fact]
    public void Target_exactly_at_the_end_of_a_full_needs_no_log()
    {
        var plan = PointInTimePlanner.Plan([Full(10, 20, 0), Log(15, 30, 1)], T0);
        Assert.Equal(["Full_20"], Names(plan));
        Assert.Null(plan.StopAt);
    }

    [Fact]
    public void Failed_backups_are_never_used()
    {
        var failed = BackupRecord.Failed(Db, Guid.NewGuid(), BackupType.Full, "disco cheio", null, T0.AddMinutes(3));
        var plan = PointInTimePlanner.Plan([Full(10, 20, 0), Log(15, 30, 1), Log(30, 40, 4), failed], T0.AddMinutes(3.5));
        Assert.Equal("Full_20", plan.Files[0].FileName);
    }

    [Fact]
    public void Target_before_the_first_full_is_refused()
    {
        var ex = Assert.Throws<DomainException>(() => PointInTimePlanner.Plan([Full(10, 20, 5)], T0));
        Assert.Contains("antes do primeiro backup completo", ex.Message);
    }

    [Fact]
    public void Target_after_the_last_log_says_the_latest_point()
    {
        var ex = Assert.Throws<DomainException>(() => PointInTimePlanner.Plan([Full(10, 20, 0), Log(15, 30, 1)], T0.AddMinutes(2)));
        Assert.Contains("mais recente recuperável", ex.Message);
    }

    [Fact]
    public void Gap_in_the_log_chain_is_refused_with_its_interval()
    {
        var ex = Assert.Throws<DomainException>(() => PointInTimePlanner.Plan([Full(10, 20, 0), Log(15, 30, 1), Log(35, 40, 3)], T0.AddMinutes(2.5)));
        Assert.Contains("lacuna", ex.Message);
    }

    [Fact]
    public void Logs_of_a_recreated_database_are_ignored()
    {
        // Banco recriado (laboratório): logs da encarnação antiga, de outro fork e anteriores ao completo, com LSNs altos.
        var old = Guid.NewGuid();
        var plan = PointInTimePlanner.Plan([Log(25, 35, 10, old), Log(35, 45, 20, old), Full(10, 20, 60), Log(15, 30, 61), Log(30, 40, 62)],
            T0.AddMinutes(62));
        Assert.Equal(3, plan.Files.Count);
        Assert.All(plan.Files.Skip(1), f => Assert.Equal(Fork, f.RecoveryForkId));
    }

    [Fact]
    public void Log_from_another_fork_is_refused()
    {
        var ex = Assert.Throws<DomainException>(() => PointInTimePlanner.Plan([Full(10, 20, 0), Log(15, 30, 1, Guid.NewGuid())], T0.AddMinutes(0.5)));
        Assert.Contains("fork", ex.Message);
    }

    [Fact]
    public void Window_goes_from_the_oldest_full_to_the_end_of_the_contiguous_chain()
    {
        var w = PointInTimePlanner.Window([Full(10, 20, 0), Log(15, 30, 1), Full(30, 40, 2), Log(35, 50, 3), Log(50, 60, 4)]);
        Assert.Equal((T0, T0.AddMinutes(4)), (w!.Earliest, w.Latest));
        Assert.Null(PointInTimePlanner.Window([Log(1, 2, 1)]));
    }
}
