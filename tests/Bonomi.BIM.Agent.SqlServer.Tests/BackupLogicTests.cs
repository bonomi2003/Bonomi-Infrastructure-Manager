using System.Security.Cryptography;
using Bonomi.BIM.Agent.SqlServer;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

[Trait("Req", "RF067")]
public class BackupSchedulerTests
{
    private static readonly BackupPolicy Policy = new(new TimeOnly(2, 0), LogIntervalSeconds: 30);
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void First_ever_backup_is_full()
        => Assert.Equal([SqlBackupKind.Full], BackupScheduler.Due(Policy, "FULL", new LastBackups(null, null), Now));

    [Fact]
    public void Full_runs_once_a_day_after_the_configured_time()
    {
        Assert.Empty(BackupScheduler.Due(Policy, "SIMPLE", new LastBackups(new DateTimeOffset(Now.Date.AddHours(2).AddMinutes(1), TimeSpan.Zero), null), Now));
        Assert.Equal([SqlBackupKind.Full], BackupScheduler.Due(Policy, "SIMPLE", new LastBackups(Now.AddDays(-1), null), Now));
        // antes do horário do dia, o completo de ontem ainda vale
        var early = new DateTimeOffset(2026, 12, 9, 1, 0, 0, TimeSpan.Zero);
        Assert.Empty(BackupScheduler.Due(Policy, "SIMPLE", new LastBackups(early.AddHours(-22), null), early));
    }

    [Fact]
    public void Log_runs_on_interval_only_in_full_recovery()
    {
        var last = new LastBackups(Now.AddHours(-1), Now.AddSeconds(-31));
        Assert.Equal([SqlBackupKind.Log], BackupScheduler.Due(Policy, "FULL", last, Now));
        Assert.Empty(BackupScheduler.Due(Policy, "FULL", last with { Log = Now.AddSeconds(-10) }, Now));
        Assert.Empty(BackupScheduler.Due(Policy, "SIMPLE", last, Now));
    }

    [Fact]
    public void Full_has_priority_over_log_in_the_same_cycle()
        => Assert.Equal([SqlBackupKind.Full], BackupScheduler.Due(Policy, "FULL", new LastBackups(Now.AddDays(-2), Now.AddMinutes(-5)), Now));

    [Fact]
    public void Disabled_log_policy_skips_logs()
        => Assert.Empty(BackupScheduler.Due(Policy with { LogIntervalSeconds = 0 }, "FULL", new LastBackups(Now.AddHours(-1), null), Now));
}

[Trait("Req", "RF070")]
public class BackupTransferTests : IDisposable
{
    private readonly string _src = Path.Combine(Path.GetTempPath(), $"bim-src-{Guid.NewGuid():N}");
    private readonly string _dst = Path.Combine(Path.GetTempPath(), $"bim-dst-{Guid.NewGuid():N}");

    public BackupTransferTests() { Directory.CreateDirectory(_src); }

    private async Task<(string Path, string Sha)> FileAsync(string name = "Fiado_FULL.bak")
    {
        var p = Path.Combine(_src, name);
        var bytes = RandomNumberGenerator.GetBytes(300_000);
        await File.WriteAllBytesAsync(p, bytes);
        return (p, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    [Fact]
    public async Task Copies_and_verifies_hash_at_destination()
    {
        var (path, sha) = await FileAsync();
        Assert.Equal(sha, await BackupHasher.ComputeSha256Async(path, default));

        var error = await new BackupTransfer(_dst).TransferAsync(path, "Fiado", sha, default);

        Assert.Null(error);
        var copied = Path.Combine(_dst, "Fiado", "Fiado_FULL.bak");
        Assert.Equal(sha, await BackupHasher.ComputeSha256Async(copied, default));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dst, "Fiado"), "*.partial"));
    }

    [Fact]
    public async Task Hash_mismatch_is_refused_and_leaves_nothing_behind()
    {
        var (path, _) = await FileAsync();

        var error = await new BackupTransfer(_dst).TransferAsync(path, "Fiado", new string('0', 64), default);

        Assert.Contains("SHA-256", error);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dst, "Fiado")));
    }

    public void Dispose()
    {
        foreach (var d in new[] { _src, _dst }) if (Directory.Exists(d)) Directory.Delete(d, true);
    }
}
