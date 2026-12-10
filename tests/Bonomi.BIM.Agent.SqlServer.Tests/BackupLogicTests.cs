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

    // Política do Fiado Digital (SDD §19.2): diferencial a cada 6 h e mensal COPY_ONLY no dia 1.
    private static readonly BackupPolicy Fiado = Policy with { DifferentialIntervalHours = 6, MonthlyDay = 1, MonthlyAtUtc = new TimeOnly(3, 0) };

    [Fact, Trait("Req", "RF065")]
    public void Differential_runs_every_n_hours_after_the_last_full_or_differential()
    {
        var todaysFull = new DateTimeOffset(Now.Date.AddHours(2).AddMinutes(1), TimeSpan.Zero); // 10 h antes de Now
        var last = new LastBackups(todaysFull, Now.AddSeconds(-5), Differential: null, Monthly: Now.AddDays(-8));
        Assert.Equal([SqlBackupKind.Differential], BackupScheduler.Due(Fiado, "FULL", last, Now));
        Assert.Empty(BackupScheduler.Due(Fiado, "FULL", last with { Differential = Now.AddHours(-1) }, Now));
        Assert.Empty(BackupScheduler.Due(Fiado, "FULL", last, todaysFull.AddHours(5)));      // menos de 6 h depois do completo
        Assert.Empty(BackupScheduler.Due(Policy, "FULL", last, Now));                         // sem diferencial na política
    }

    [Fact, Trait("Req", "RF067")]
    public void Monthly_copy_only_runs_once_on_the_configured_day()
    {
        var day1 = new DateTimeOffset(2026, 12, 1, 3, 5, 0, TimeSpan.Zero);
        var fresh = new LastBackups(new DateTimeOffset(2026, 12, 1, 2, 1, 0, TimeSpan.Zero), day1.AddSeconds(-5), day1.AddMinutes(-60), null);
        Assert.Equal([SqlBackupKind.Monthly], BackupScheduler.Due(Fiado, "FULL", fresh, day1));
        Assert.Equal([SqlBackupKind.Monthly], BackupScheduler.Due(Fiado, "FULL", fresh with { Monthly = new DateTimeOffset(2026, 11, 1, 3, 0, 1, TimeSpan.Zero) }, day1));
        Assert.Empty(BackupScheduler.Due(Fiado, "FULL", fresh with { Monthly = day1.AddMinutes(-1) }, day1));
        // antes do horário no dia 1, ainda vale o do mês anterior
        Assert.Empty(BackupScheduler.Due(Fiado, "FULL", fresh with { Monthly = new DateTimeOffset(2026, 11, 1, 3, 0, 1, TimeSpan.Zero) }, day1.AddHours(-1)));
    }

    [Fact]
    public void Monthly_day_beyond_month_end_runs_on_the_last_day()
    {
        var policy = Fiado with { MonthlyDay = 31 };
        var feb28 = new DateTimeOffset(2027, 2, 28, 4, 0, 0, TimeSpan.Zero);
        var last = new LastBackups(new DateTimeOffset(2027, 2, 28, 2, 1, 0, TimeSpan.Zero), feb28.AddSeconds(-5), feb28.AddMinutes(-30), new DateTimeOffset(2027, 1, 31, 3, 1, 0, TimeSpan.Zero));
        Assert.Equal([SqlBackupKind.Monthly], BackupScheduler.Due(policy, "FULL", last, feb28));
    }

    [Fact]
    public void Disabled_full_never_runs_but_the_first_one_is_still_required()
    {
        var p = Policy with { FullEnabled = false };
        Assert.Equal([SqlBackupKind.Full], BackupScheduler.Due(p, "FULL", new LastBackups(null, null), Now));
        Assert.Empty(BackupScheduler.Due(p, "SIMPLE", new LastBackups(Now.AddDays(-3), null), Now));
    }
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

/// <summary>Retenção que preserva a cadeia (SDD §19.2, RF072): função pura, testada antes da limpeza real.</summary>
[Trait("Req", "RF072")]
public class RetentionPlannerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly BackupPolicy Policy = new(new TimeOnly(2, 0), 30) { FullRetentionDays = 30, DifferentialRetentionDays = 7, LogRetentionDays = 7, MonthlyRetentionMonths = 12 };

    private static BackupFileInfo F(SqlBackupKind kind, double daysAgo) => new($"{kind}-{daysAgo}", kind, Now.AddDays(-daysAgo));

    private static string[] Deleted(params BackupFileInfo[] files)
        => RetentionPlanner.FilesToDelete(files, Policy, Now).Select(f => f.Path).OrderBy(x => x).ToArray();

    [Fact]
    public void Nothing_is_deleted_without_a_full_backup()
        => Assert.Empty(Deleted(F(SqlBackupKind.Log, 40), F(SqlBackupKind.Differential, 40)));

    [Fact]
    public void Keeps_the_full_that_anchors_the_oldest_point_inside_log_retention_and_everything_after_it()
    {
        // completos diários; logs de 10, 8 e 6 dias. O ponto mais antigo coberto é "7 dias atrás": precisa do completo
        // de 7,5 dias (o mais novo antes do corte) e de todos os logs depois dele, mesmo o de 7,4 dias.
        var deleted = Deleted(F(SqlBackupKind.Full, 9.5), F(SqlBackupKind.Full, 7.5), F(SqlBackupKind.Full, 1),
            F(SqlBackupKind.Log, 10), F(SqlBackupKind.Log, 8), F(SqlBackupKind.Log, 7.4), F(SqlBackupKind.Log, 6));
        Assert.Equal(["Log-10", "Log-8"], deleted);
    }

    [Fact]
    public void Fulls_older_than_their_retention_go_except_the_anchor()
    {
        var deleted = Deleted(F(SqlBackupKind.Full, 45), F(SqlBackupKind.Full, 31), F(SqlBackupKind.Full, 20), F(SqlBackupKind.Full, 1));
        Assert.Equal(["Full-31", "Full-45"], deleted);
    }

    [Fact]
    public void Old_fulls_survive_when_they_are_the_only_chain_base()
    {
        // só um completo, de 40 dias, com logs contínuos desde então: é a âncora, não pode ir embora
        Assert.Empty(Deleted(F(SqlBackupKind.Full, 40), F(SqlBackupKind.Log, 39), F(SqlBackupKind.Log, 1)));
    }

    [Fact]
    public void Differentials_before_the_anchor_and_older_than_retention_go()
    {
        var deleted = Deleted(F(SqlBackupKind.Full, 8), F(SqlBackupKind.Full, 1),
            F(SqlBackupKind.Differential, 8.5), F(SqlBackupKind.Differential, 7.9), F(SqlBackupKind.Differential, 2));
        Assert.Equal(["Differential-8.5"], deleted);
    }

    [Fact, Trait("Req", "RF067")]
    public void Monthly_copies_follow_their_own_months_and_never_anchor_the_chain()
    {
        var deleted = Deleted(F(SqlBackupKind.Monthly, 400), F(SqlBackupKind.Monthly, 300), F(SqlBackupKind.Monthly, 9),
            F(SqlBackupKind.Full, 1), F(SqlBackupKind.Log, 8));
        Assert.Equal(["Log-8", "Monthly-400"], deleted);
    }
}
