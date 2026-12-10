using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Acronis;
using Bonomi.BIM.Domain.Alerts;

namespace Bonomi.BIM.UnitTests.Acronis;

[Trait("Module", "MOD-07")]
public class AcronisDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static AcronisResourceStatus Machine(string status = "ok", params AcronisPolicyStatus[] policies)
        => new("res-1", "SQL-01.bonomi.local", status, "Diário SQL", policies);

    private static AcronisPolicyStatus Backup(double hoursAgo, double? failedHoursAgo = null) => new("policy.backup.machine",
        Now.AddHours(-(failedHoursAgo ?? hoursAgo)), Now.AddHours(-hoursAgo), Now.AddHours(24 - hoursAgo));

    [Theory, Trait("Req", "RF071")]
    [InlineData("https://br01-cloud.acronis.com", true)]
    [InlineData("https://br01-cloud.acronis.com/", true)]
    [InlineData("http://br01-cloud.acronis.com", false)]
    [InlineData("http://localhost:9000", true)]
    [InlineData("http://hooks:9000", true)]
    [InlineData("http://10.0.0.5", true)]
    [InlineData("http://192.168.1.10:8080", true)]
    [InlineData("http://8.8.8.8", false)]
    [InlineData("ftp://x.acronis.com", false)]
    [InlineData("nao-e-url", false)]
    public void Datacenter_url_is_https_or_internal_http(string url, bool allowed)
        => Assert.Equal(allowed, AcronisIntegration.IsAllowedUrl(url));

    [Fact, Trait("Req", "RF071")]
    public void Integration_validates_and_keeps_secret_when_not_resent()
    {
        Assert.Throws<DomainException>(() => AcronisIntegration.Create("http://evil.com", "id", null, "s", true, Now));
        Assert.Throws<DomainException>(() => AcronisIntegration.Create("https://br01-cloud.acronis.com", " ", null, "s", true, Now));
        Assert.Throws<DomainException>(() => AcronisIntegration.Create("https://br01-cloud.acronis.com", "id", null, null, true, Now));
        Assert.Throws<DomainException>(() => AcronisIntegration.Create("https://br01-cloud.acronis.com", "id", "nao-guid", "s", true, Now));

        var i = AcronisIntegration.Create("https://br01-cloud.acronis.com/", "client-1", null, "cifrado", true, Now);
        Assert.Equal("https://br01-cloud.acronis.com", i.DatacenterUrl);
        i.Update("https://br01-cloud.acronis.com", "client-2", "6a1b6b2e-6f1c-4b9a-9a55-2f1e8f0b7c11", null, false, Now);
        Assert.Equal("cifrado", i.ProtectedSecret);
        Assert.Equal("client-2", i.ClientId);
        Assert.False(i.Enabled);

        i.RecordSync(false, "HTTP 401", Now);
        Assert.Equal("HTTP 401", i.LastError);
        Assert.Null(i.LastSyncAt);
        i.RecordSync(true, null, Now.AddMinutes(1));
        Assert.Null(i.LastError);
        Assert.Equal(Now.AddMinutes(1), i.LastSyncAt);
    }

    [Fact, Trait("Req", "RF071")]
    public void Workload_age_counts_only_backup_policies()
    {
        var w = AcronisWorkload.Create(Machine("ok",
            new AcronisPolicyStatus("policy.security.antimalware_protection", Now, Now, null), Backup(5)), null, Now);
        Assert.True(w.HasBackupPlan);
        Assert.Equal(5, w.HoursSinceSuccess(Now)!.Value, 3);
        Assert.Equal(0, w.StatusLevel);
        Assert.Equal(Now.AddHours(19), w.NextBackupRun);
    }

    [Fact, Trait("Req", "RF071")]
    public void Workload_with_several_backup_plans_uses_the_oldest_success()
    {
        var w = AcronisWorkload.Create(Machine("ok", Backup(5), Backup(30)), null, Now);
        Assert.Equal(30, w.HoursSinceSuccess(Now)!.Value, 3);
    }

    [Fact, Trait("Req", "RF071")]
    public void Workload_never_backed_up_counts_from_first_seen_and_without_plan_has_no_age()
    {
        var never = AcronisWorkload.Create(Machine("ok", new AcronisPolicyStatus("policy.backup.machine", null, null, null)), null, Now);
        Assert.Equal(3, never.HoursSinceSuccess(Now.AddHours(3))!.Value, 3);

        var noPlan = AcronisWorkload.Create(Machine("no_policies_applied"), null, Now);
        Assert.False(noPlan.HasBackupPlan);
        Assert.Null(noPlan.HoursSinceSuccess(Now));
        Assert.Equal(0, noPlan.StatusLevel);
    }

    [Theory, Trait("Req", "RF071")]
    [InlineData("ok", 0)]
    [InlineData("OK", 0)]
    [InlineData("warning", 1)]
    [InlineData("error", 2)]
    [InlineData("critical", 2)]
    [InlineData("no_policies_applied", 0)]
    [InlineData("algo_novo", 0)]
    public void Status_maps_to_level(string status, int level)
        => Assert.Equal(level, AcronisWorkload.Create(Machine(status, Backup(1)), null, Now).StatusLevel);

    [Fact, Trait("Req", "RF071")]
    public void Update_refreshes_and_removed_workload_comes_back()
    {
        var w = AcronisWorkload.Create(Machine("ok", Backup(5)), null, Now);
        var server = Guid.NewGuid();
        w.MarkRemoved(Now.AddHours(1));
        Assert.True(w.Removed);
        w.Update(Machine("error", Backup(2, failedHoursAgo: 1)), server, Now.AddHours(2));
        Assert.False(w.Removed);
        Assert.Equal(2, w.StatusLevel);
        Assert.Equal(server, w.ServerId);
        Assert.Equal(Now.AddHours(-1), w.LastBackupRun);
        Assert.Equal(Now.AddHours(-2), w.LastBackupSuccess);
    }

    [Theory, Trait("Req", "RF071")]
    [InlineData("SQL-01", 0)]
    [InlineData("sql-01.bonomi.local", 0)]
    [InlineData("SQL-01.OUTRO.DOMINIO", 0)]
    [InlineData("web-01", 1)]
    [InlineData("SQL-02", -1)]
    public void Machine_is_linked_to_server_by_short_name_or_hostname(string acronisName, int expected)
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var servers = new[] { (ids[0], "SQL-01", "sql-01.bonomi.local"), (ids[1], "Servidor Web", "WEB-01.bonomi.local") };
        Assert.Equal(expected < 0 ? null : ids[expected], AcronisMatcher.Match(acronisName, servers));
    }

    [Fact, Trait("Req", "RF071")]
    public void Default_rules_include_acronis()
    {
        var keys = AlertRule.Defaults().Select(r => r.Key).ToList();
        Assert.Contains(AlertRule.Keys.AcronisBackupAge, keys);
        Assert.Contains(AlertRule.Keys.AcronisStatus, keys);
        Assert.Contains(AlertRule.Keys.AcronisSync, keys);
        var age = AlertRule.Defaults().Single(r => r.Key == AlertRule.Keys.AcronisBackupAge);
        Assert.Equal(AlertLevel.Warning, age.Evaluate([27]));
        Assert.Equal(AlertLevel.Critical, age.Evaluate([51]));
    }
}
