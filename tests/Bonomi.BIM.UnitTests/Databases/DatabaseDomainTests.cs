using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Databases;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.UnitTests.Databases;

[Trait("Req", "RF062")]
public class ExpressLimitsTests
{
    private const long GB = 1024L * 1024 * 1024;

    [Theory]
    [InlineData(false, 50 * GB, ExpressLimitStatus.NotApplicable)]
    [InlineData(true, 1 * GB, ExpressLimitStatus.Ok)]
    [InlineData(true, 8 * GB, ExpressLimitStatus.Warning)]
    [InlineData(true, 10_400_000_000, ExpressLimitStatus.Critical)]
    public void Evaluates_the_ten_gigabyte_limit(bool express, long dataBytes, ExpressLimitStatus expected)
        => Assert.Equal(expected, ExpressLimits.Evaluate(express, dataBytes).Status);

    [Fact]
    public void Reports_usage_percent()
        => Assert.Equal(50, ExpressLimits.Evaluate(true, 5 * GB).UsagePercent);
}

[Trait("Req", "RF051")]
public class DatabaseInventoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Server = Guid.NewGuid();

    private static DatabaseSnapshot Snap(string name, string instance = "MSSQLSERVER", long data = 100_000_000)
        => new(instance, "16.0.4135.4", "Express Edition (64-bit)", 4, name, "ONLINE", "FULL", data, 20_000_000, 5_000_000, 3);

    [Fact]
    public void Adds_updates_and_removes_by_instance_and_name()
    {
        var first = DatabaseInventory.Reconcile(Server, [], [Snap("FiadoDigital"), Snap("Outro")], Now);
        Assert.Equal(2, first.Added.Count);
        var fiado = first.Added.Single(d => d.Name == "FiadoDigital");
        Assert.True(fiado.IsExpress);
        Assert.Equal(RecoveryModel.Full, fiado.RecoveryModel);

        var second = DatabaseInventory.Reconcile(Server, first.Added, [Snap("fiadodigital", data: 200_000_000)], Now.AddMinutes(1));

        Assert.Empty(second.Added);
        Assert.Equal("Outro", Assert.Single(second.Removed).Name);
        Assert.Equal(200_000_000, fiado.DataSizeBytes);
        Assert.Equal(Now.AddMinutes(1), fiado.ReportedAt);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_name_is_rejected(string name)
        => Assert.Throws<DomainException>(() => DatabaseInventory.Reconcile(Server, [], [Snap(name)], Now));

    [Theory]
    [InlineData("SIMPLE", RecoveryModel.Simple)]
    [InlineData("BULK_LOGGED", RecoveryModel.BulkLogged)]
    [InlineData("FULL", RecoveryModel.Full)]
    [InlineData("x", RecoveryModel.Unknown)]
    public void Recovery_model_is_parsed(string raw, RecoveryModel expected)
        => Assert.Equal(expected, RecoveryModels.Parse(raw));
}

[Trait("Req", "RF076")]
public class BackupChainAnalyzerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 2, 0, 0, TimeSpan.Zero);
    private static readonly Guid Db = Guid.NewGuid();
    private static readonly Guid Fork = Guid.NewGuid();

    private static BackupRecord Full(decimal first, decimal last, int minutes = 0, Guid? fork = null)
        => BackupRecord.Succeeded(Db, Guid.NewGuid(), BackupType.Full, new BackupDetails(
            $"full_{last}.bak", $"/b/full_{last}.bak", 1000, new string('a', 64), first, last, first, 0, fork ?? Fork, fork ?? Fork,
            Guid.NewGuid(), T0.AddMinutes(minutes), T0.AddMinutes(minutes).AddSeconds(5)), null, T0);

    private static BackupRecord Log(decimal first, decimal last, int minutes, Guid? fork = null, Guid? firstFork = null)
        => BackupRecord.Succeeded(Db, Guid.NewGuid(), BackupType.TransactionLog, new BackupDetails(
            $"log_{last}.trn", $"/b/log_{last}.trn", 100, new string('b', 64), first, last, first, 0, fork ?? Fork, firstFork ?? fork ?? Fork,
            Guid.NewGuid(), T0.AddMinutes(minutes), T0.AddMinutes(minutes).AddSeconds(1)), null, T0);

    [Fact]
    public void Without_full_backup_there_is_no_chain()
        => Assert.Equal(BackupChainState.NoFullBackup, BackupChainAnalyzer.Analyze([Log(10, 20, 1)]).State);

    [Fact]
    public void Full_only_is_healthy_with_recovery_point_at_full()
    {
        var full = Full(10, 20);
        var r = BackupChainAnalyzer.Analyze([full]);
        Assert.Equal(BackupChainState.Healthy, r.State);
        Assert.Equal(full.FinishedAt, r.RecoveryPoint);
    }

    [Fact]
    public void Continuous_logs_are_healthy_and_recovery_point_is_last_log()
    {
        var last = Log(30, 40, 3);
        var r = BackupChainAnalyzer.Analyze([Full(10, 20), Log(15, 30, 2), last]);
        Assert.Equal(BackupChainState.Healthy, r.State);
        Assert.Equal(last.FinishedAt, r.RecoveryPoint);
        Assert.Equal(2, r.LogsSinceFull);
    }

    [Fact]
    public void Gap_between_logs_breaks_the_chain()
    {
        var r = BackupChainAnalyzer.Analyze([Full(10, 20), Log(15, 30, 2), Log(35, 40, 3)]);
        Assert.Equal(BackupChainState.Broken, r.State);
        Assert.Equal(30, r.BrokenAfterLsn);
    }

    [Fact]
    public void First_log_must_cover_the_full_backup()
    {
        var r = BackupChainAnalyzer.Analyze([Full(10, 20), Log(25, 30, 2)]);
        Assert.Equal(BackupChainState.Broken, r.State);
        Assert.Equal(20, r.BrokenAfterLsn);
    }

    [Fact]
    public void Different_recovery_fork_is_reported()
        => Assert.Equal(BackupChainState.ForkMismatch,
            BackupChainAnalyzer.Analyze([Full(10, 20), Log(15, 30, 2, fork: Guid.NewGuid())]).State);

    [Fact]
    public void Uses_the_latest_full_and_ignores_older_logs()
    {
        var r = BackupChainAnalyzer.Analyze([Full(10, 20, 0), Log(15, 30, 1), Full(40, 50, 10), Log(30, 60, 11)]);
        Assert.Equal(BackupChainState.Healthy, r.State);
        Assert.Equal(1, r.LogsSinceFull);
    }

    [Fact]
    public void Logs_of_a_recreated_database_are_ignored()
    {
        // Laboratório: o LabDb foi recriado; logs do banco antigo (outro fork, anteriores ao completo atual) tinham LSN maior
        // que o completo novo e a tela acusava "Fork divergente".
        var old = Guid.NewGuid();
        var last = Log(30, 40, 62);
        var r = BackupChainAnalyzer.Analyze([Log(500, 600, 10, fork: old), Log(600, 700, 20, fork: old), Full(10, 20, 60), Log(15, 30, 61), last]);
        Assert.Equal(BackupChainState.Healthy, r.State);
        Assert.Equal(last.FinishedAt, r.RecoveryPoint);
        Assert.Equal(2, r.LogsSinceFull);
    }

    [Fact]
    public void Log_that_crosses_the_fork_after_a_failover_keeps_the_chain()
    {
        var next = Guid.NewGuid();
        var last = Log(40, 50, 4, fork: next);
        var r = BackupChainAnalyzer.Analyze([Full(10, 20), Log(15, 30, 2), Log(30, 40, 3, fork: next, firstFork: Fork), last]);
        Assert.Equal(BackupChainState.Healthy, r.State);
        Assert.Equal(last.FinishedAt, r.RecoveryPoint);
    }

    [Fact]
    public void Failed_backups_are_ignored()
    {
        var failed = BackupRecord.Failed(Db, Guid.NewGuid(), BackupType.TransactionLog, "disco cheio", null, T0.AddMinutes(2));
        var r = BackupChainAnalyzer.Analyze([Full(10, 20), failed, Log(15, 30, 3)]);
        Assert.Equal(BackupChainState.Healthy, r.State);
    }

    [Fact]
    public void Duplicated_log_report_does_not_break_the_chain()
    {
        var r = BackupChainAnalyzer.Analyze([Full(10, 20), Log(15, 30, 2), Log(15, 30, 2), Log(30, 40, 3)]);
        Assert.Equal(BackupChainState.Healthy, r.State);
    }
}

[Trait("Req", "RF075")]
public class BackupRecordTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 2, 0, 0, TimeSpan.Zero);

    private static BackupDetails Details(decimal first = 10, decimal last = 20, string sha = "", long size = 100)
        => new("f.bak", "/b/f.bak", size, sha == "" ? new string('c', 64) : sha, first, last, first, 0, Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), T0, T0.AddSeconds(3));

    [Fact]
    public void Successful_backup_keeps_metadata_and_becomes_restore_metadata()
    {
        var b = BackupRecord.Succeeded(Guid.NewGuid(), Guid.NewGuid(), BackupType.Full, Details(), Guid.NewGuid(), T0);
        Assert.Equal(BackupRecordStatus.Verified, b.Status);
        Assert.Equal(TimeSpan.FromSeconds(3), b.Duration);
        var m = b.ToMetadata();
        Assert.True(m.ChecksumVerified);
        Assert.Equal(20, m.LastLsn);
    }

    [Theory]
    [InlineData(20, 10, "", 100)]       // LSN invertido
    [InlineData(10, 20, "xyz", 100)]    // SHA-256 inválido
    [InlineData(10, 20, "", 0)]         // tamanho zero
    public void Inconsistent_metadata_is_rejected(decimal first, decimal last, string sha, long size)
        => Assert.Throws<DomainException>(() =>
            BackupRecord.Succeeded(Guid.NewGuid(), Guid.NewGuid(), BackupType.Full, Details(first, last, sha, size), null, T0));

    [Fact]
    public void Transfer_failure_marks_the_backup()
    {
        var b = BackupRecord.Succeeded(Guid.NewGuid(), Guid.NewGuid(), BackupType.TransactionLog, Details(), null, T0);
        b.MarkTransferFailed("hash divergente");
        Assert.Equal(BackupRecordStatus.TransferFailed, b.Status);
        Assert.False(b.ToMetadata().ChecksumVerified);
    }
}
