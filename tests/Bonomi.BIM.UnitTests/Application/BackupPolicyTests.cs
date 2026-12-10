using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Databases;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Databases;

namespace Bonomi.BIM.UnitTests.Application;

/// <summary>Política de backup por banco e teste de restauração semanal (SDD §19.2, §19.3).</summary>
public class BackupPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 5, 0, 0, TimeSpan.Zero); // domingo, 05:00 UTC
    private static readonly Actor Dba = new("dba@bonomi", "10.0.0.7");
    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _servers = new();
    private readonly InMemoryDatabaseRepository _dbs = new();
    private readonly InMemoryAgentCommandRepository _commands = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly ServerService _serverService;
    private readonly DatabaseService _sut;

    public BackupPolicyTests()
    {
        _serverService = new ServerService(_servers, _audit, _clock, new FakeCertificateAuthority(), _commands);
        _sut = new DatabaseService(_servers, _dbs, _commands, _audit, _clock);
    }

    private async Task<(Guid AgentId, string Thumb, Guid DatabaseId)> DatabaseAsync(bool withFull = true, string state = "ONLINE")
    {
        var reg = await _serverService.RegisterAsync(new CreateServerRequest("SQL-01", null, "10.8.0.21", null, Guid.NewGuid(), null, null, null), Dba, default);
        var en = await _serverService.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.4.0", "CSR"), "ip", default);
        var thumb = _servers.Servers.Single(s => s.Id == reg.Server.Id).Agent!.CertificateThumbprint!;
        await _sut.ReportDatabasesAsync(en.AgentId, thumb,
            [new("MSSQLSERVER", "16.0", "Express", 4, "FiadoDigital", state, "FULL", 1, 1, 1, 0)], default);
        if (withFull)
            await _sut.ReportBackupAsync(en.AgentId, thumb, new("MSSQLSERVER", "FiadoDigital", "Full", true, null, "f.bak", "/b/f.bak", 10, new string('a', 64),
                1, 2, 1, 0, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now.AddHours(-3), Now.AddHours(-3).AddSeconds(5), null), default);
        return (en.AgentId, thumb, _dbs.Databases.Single().Id);
    }

    private static SaveBackupPolicyRequest Req(int log = 30, int diff = 6, bool retention = false, string? restoreDay = "Sunday")
        => new("02:00", true, log, diff, 1, "03:00", 30, 7, 7, 12, retention, restoreDay, "04:00");

    [Fact]
    public void Validation_rejects_bad_intervals_and_inconsistent_retention()
    {
        var ok = BackupPolicyValues.Default;
        ok.Validate();
        Assert.Throws<DomainException>(() => (ok with { LogIntervalSeconds = 5 }).Validate());
        Assert.Throws<DomainException>(() => (ok with { DifferentialIntervalHours = 25 }).Validate());
        Assert.Throws<DomainException>(() => (ok with { MonthlyDay = 32 }).Validate());
        Assert.Throws<DomainException>(() => (ok with { LogRetentionDays = 0 }).Validate());
        Assert.Throws<DomainException>(() => (ok with { LogRetentionDays = 40 }).Validate()); // logs sem o completo de que dependem
        (ok with { LogIntervalSeconds = 0, DifferentialIntervalHours = 0, MonthlyDay = 0 }).Validate();
    }

    [Fact, Trait("Req", "RF077")]
    public void Restore_test_slot_is_the_last_configured_weekday_and_time()
    {
        var p = BackupPolicyValues.Default; // domingo 04:00
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 4, 0, 0, TimeSpan.Zero), RestoreTestSchedule.LastSlot(p, Now));
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 4, 0, 0, TimeSpan.Zero), RestoreTestSchedule.LastSlot(p, Now.AddHours(-2)));
        Assert.True(RestoreTestSchedule.IsDue(p, null, Now));
        Assert.True(RestoreTestSchedule.IsDue(p, Now.AddDays(-6), Now));
        Assert.False(RestoreTestSchedule.IsDue(p, Now.AddMinutes(-30), Now));
        Assert.Null(RestoreTestSchedule.LastSlot(p with { RestoreTestDay = null }, Now));
    }

    [Fact, Trait("Req", "RF063")]
    public async Task Without_a_saved_policy_the_default_of_the_specification_applies()
    {
        var (_, _, dbId) = await DatabaseAsync();
        var p = await _sut.GetBackupPolicyAsync(dbId, default);
        Assert.True(p.IsDefault);
        Assert.Equal(("02:00", 30, 6, 1, 30, 7, 12, "Sunday"), (p.FullAtUtc, p.LogIntervalSeconds, p.DifferentialIntervalHours, p.MonthlyDay,
            p.FullRetentionDays, p.LogRetentionDays, p.MonthlyRetentionMonths, p.RestoreTestDay));
        Assert.False(p.RetentionEnabled);
    }

    [Fact, Trait("Req", "RF067")]
    public async Task Saving_validates_audits_and_reaches_the_agent()
    {
        var (agentId, thumb, dbId) = await DatabaseAsync();
        await Assert.ThrowsAsync<DomainException>(() => _sut.SaveBackupPolicyAsync(dbId, Req(log: 5), Dba, default));
        await Assert.ThrowsAsync<DomainException>(() => _sut.SaveBackupPolicyAsync(dbId, Req() with { FullAtUtc = "25:00" }, Dba, default));

        var saved = await _sut.SaveBackupPolicyAsync(dbId, Req(log: 60, diff: 0, retention: true), Dba, default);

        Assert.False(saved.IsDefault);
        Assert.Equal("dba@bonomi", saved.UpdatedBy);
        Assert.Contains(_audit.Entries, a => a.Action == "database.backup-policy" && a.Details!.Contains("log=60"));
        var forAgent = Assert.Single(await _sut.GetAgentBackupPoliciesAsync(agentId, thumb, default));
        Assert.Equal(("FiadoDigital", 60, 0, true), (forAgent.DatabaseName, forAgent.LogIntervalSeconds, forAgent.DifferentialIntervalHours, forAgent.RetentionEnabled));
    }

    [Fact, Trait("Req", "D55")]
    public async Task Automatic_backup_is_off_until_enabled_in_the_panel()
    {
        var (agentId, thumb, dbId) = await DatabaseAsync();
        Assert.False((await _sut.GetBackupPolicyAsync(dbId, default)).AutomaticEnabled);
        Assert.False(Assert.Single(await _sut.GetAgentBackupPoliciesAsync(agentId, thumb, default)).AutomaticEnabled);

        await _sut.SaveBackupPolicyAsync(dbId, Req() with { AutomaticEnabled = true }, Dba, default);

        Assert.True((await _sut.GetBackupPolicyAsync(dbId, default)).AutomaticEnabled);
        Assert.True(Assert.Single(await _sut.GetAgentBackupPoliciesAsync(agentId, thumb, default)).AutomaticEnabled);
        Assert.True(Assert.Single(await _sut.ListDatabasesAsync(null, default)).AutomaticEnabled); // a tela Bancos filtra por isso
        Assert.Contains(_audit.Entries, a => a.Action == "database.backup-policy" && a.Details!.Contains("automatico=sim"));
    }

    [Fact, Trait("Req", "RF077")]
    public async Task Weekly_restore_test_is_requested_once_when_due()
    {
        await DatabaseAsync();

        Assert.Equal(1, await _sut.RequestDueRestoreTestsAsync(default));
        Assert.Equal(0, await _sut.RequestDueRestoreTestsAsync(default));

        var cmd = Assert.Single(_commands.Commands, c => c.CommandType == AgentCommandType.RestoreTest);
        Assert.Equal("agendador", cmd.RequestedByName);
        Assert.Contains(_audit.Entries, a => a.Action == "database.restore-test" && a.Actor == "agendador");
    }

    [Fact, Trait("Req", "RF077")]
    public async Task Restore_test_skips_databases_without_full_backup_replicas_and_disabled_policies()
    {
        var (_, _, dbId) = await DatabaseAsync(withFull: false);
        Assert.Equal(0, await _sut.RequestDueRestoreTestsAsync(default));

        await _sut.SaveBackupPolicyAsync(dbId, Req(restoreDay: null), Dba, default);
        Assert.Equal(0, await _sut.RequestDueRestoreTestsAsync(default));
    }
}
