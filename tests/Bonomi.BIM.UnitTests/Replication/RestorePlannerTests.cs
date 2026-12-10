using Bonomi.BIM.Domain.Replication;
using static Bonomi.BIM.UnitTests.Replication.BackupFactory;

namespace Bonomi.BIM.UnitTests.Replication;

[Trait("Module", "MOD-07")]
public class RestorePlannerTests
{
    [Fact, Trait("Req", "RF088")]
    public void First_log_after_full_is_the_one_that_spans_full_last_lsn()
    {
        var full = Full(100, 500);
        var covered = Log(50, 400);      // totalmente coberto pelo completo
        var first = Log(400, 600);       // cruza o LastLsn do completo
        var second = Log(600, 700);

        var plan = RestorePlanner.Plan(full, restoredUpToLsn: null, new[] { second, covered, first });

        Assert.Equal(RestorePlanOutcome.Ready, plan.Outcome);
        Assert.Equal(new[] { first.Id, second.Id }, plan.FilesToRestore.Select(f => f.Id));
    }

    [Fact, Trait("Req", "RF088")]
    public void Continues_from_last_restored_lsn_in_order()
    {
        var full = Full(100, 500);
        var a = Log(400, 600); var b = Log(600, 700); var c = Log(700, 800);

        var plan = RestorePlanner.Plan(full, restoredUpToLsn: 600, new[] { c, a, b });

        Assert.Equal(new[] { b.Id, c.Id }, plan.FilesToRestore.Select(f => f.Id));
    }

    [Fact, Trait("Req", "CT010")]
    public void Already_restored_files_are_skipped_idempotently()
    {
        var full = Full(100, 500);
        var a = Log(400, 600); var b = Log(600, 700);

        var plan = RestorePlanner.Plan(full, restoredUpToLsn: 700, new[] { a, b, b });

        Assert.Equal(RestorePlanOutcome.UpToDate, plan.Outcome);
        Assert.Empty(plan.FilesToRestore);
    }

    [Fact, Trait("Req", "CT009")]
    public void Gap_blocks_chain_and_nothing_after_gap_is_restored()
    {
        var full = Full(100, 500);
        var a = Log(400, 600);
        // falta 600..700
        var c = Log(700, 800);

        var plan = RestorePlanner.Plan(full, restoredUpToLsn: null, new[] { a, c });

        Assert.Equal(RestorePlanOutcome.Blocked, plan.Outcome);
        Assert.Equal(ChainBreakReason.MissingLog, plan.BreakReason);
        Assert.Equal(new[] { a.Id }, plan.FilesToRestore.Select(f => f.Id)); // aplica até a lacuna
        Assert.Equal(600m, plan.ExpectedNextFirstLsn);
    }

    [Fact, Trait("Req", "CT008")]
    public void Corrupted_file_is_rejected_and_blocks_chain()
    {
        var full = Full(100, 500);
        var a = Log(400, 600);
        var corrupted = Log(600, 700, checksumOk: false);
        var c = Log(700, 800);

        var plan = RestorePlanner.Plan(full, null, new[] { a, corrupted, c });

        Assert.Equal(RestorePlanOutcome.Blocked, plan.Outcome);
        Assert.Equal(ChainBreakReason.MissingLog, plan.BreakReason);
        Assert.Contains(corrupted.Id, plan.RejectedFiles.Select(f => f.Id));
        Assert.Equal(new[] { a.Id }, plan.FilesToRestore.Select(f => f.Id));
    }

    [Fact, Trait("Req", "RF087")]
    public void Different_recovery_fork_breaks_chain()
    {
        var full = Full(100, 500);
        var a = Log(400, 600);
        var otherFork = Log(600, 700, fork: Guid.NewGuid());

        var plan = RestorePlanner.Plan(full, null, new[] { a, otherFork });

        Assert.Equal(RestorePlanOutcome.Blocked, plan.Outcome);
        Assert.Equal(ChainBreakReason.RecoveryForkMismatch, plan.BreakReason);
        Assert.Equal(new[] { a.Id }, plan.FilesToRestore.Select(f => f.Id));
    }

    [Fact, Trait("Req", "RF111"), Trait("CT", "CT017")]
    public void Log_that_starts_on_the_current_fork_crosses_into_the_new_one()
    {
        // Troca planejada: o antigo primário parou no tail-log (fork F0); o novo primário recuperou (fork F1)
        // e o primeiro log dele começa em F0 e termina em F1. A partir daí a cadeia segue em F1.
        var full = Full(100, 500);
        var f1 = Guid.NewGuid();
        var crossing = Log(600, 700, fork: f1) with { FirstRecoveryForkId = BackupFactory.Fork };
        var after = Log(700, 800, fork: f1);
        var foreign = Log(800, 900, fork: Guid.NewGuid());

        var plan = RestorePlanner.Plan(full, 600, new[] { after, crossing, foreign });

        Assert.Equal(new[] { crossing.Id, after.Id }, plan.FilesToRestore.Select(f => f.Id));
        Assert.Equal(ChainBreakReason.RecoveryForkMismatch, plan.BreakReason);
    }

    [Fact]
    public void No_logs_yet_means_up_to_date_after_full()
    {
        var plan = RestorePlanner.Plan(Full(100, 500), null, Array.Empty<BackupFileMetadata>());
        Assert.Equal(RestorePlanOutcome.UpToDate, plan.Outcome);
    }

    [Fact]
    public void Base_backup_must_be_full_with_valid_checksum()
    {
        Assert.Throws<Bonomi.BIM.Domain.DomainException>(() => RestorePlanner.Plan(Log(1, 2), null, []));
        var badFull = Full(100, 500) with { ChecksumVerified = false };
        Assert.Throws<Bonomi.BIM.Domain.DomainException>(() => RestorePlanner.Plan(badFull, null, []));
    }

    [Fact, Trait("Req", "RF095")]
    public void Recovery_point_is_finish_time_of_last_restorable_log()
    {
        var full = Full(100, 500);
        var a = Log(400, 600, secondsAfterT0: 30); var b = Log(600, 700, secondsAfterT0: 60);

        var plan = RestorePlanner.Plan(full, null, new[] { a, b });

        Assert.Equal(T0.AddSeconds(60), plan.RecoveryPointAfterRestore);
    }
}
