using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.UnitTests.Replication;

internal static class SyncData
{
    public static readonly DateTimeOffset Now = new(2026, 12, 9, 15, 0, 0, TimeSpan.Zero);
    public static readonly Guid Sql01 = Guid.Parse("00000000-0000-0000-0000-000000000001");
    public static readonly Guid Sql02 = Guid.Parse("00000000-0000-0000-0000-000000000002");
    public static readonly Guid Sql03 = Guid.Parse("00000000-0000-0000-0000-000000000003");

    public static ReplicationGroupDefinition Definition(string[]? databases = null, Dictionary<Guid, string>? secondaries = null)
        => new(Guid.NewGuid(), "SQL-FIADO-01", Sql01,
            (secondaries ?? new() { [Sql02] = @"\\SQL-02\bim-inbox" }).Keys.ToArray(),
            30, new LagThresholds(120, 600), FailoverMode.Manual,
            databases ?? ["FiadoDigital"],
            secondaries ?? new() { [Sql02] = @"\\SQL-02\bim-inbox" });

    public static ReplicationGroup Group(string[]? databases = null) => ReplicationGroup.Create(Definition(databases), Now);
}

[Trait("Req", "RF079")]
public class ReplicationGroupSyncTests
{
    [Fact, Trait("Req", "RF081")]
    public void Keeps_several_databases_without_duplicates()
    {
        var g = SyncData.Group([" FiadoDigital ", "Relatorios", "fiadodigital"]);
        Assert.Equal(["FiadoDigital", "Relatorios"], g.Databases);
    }

    [Fact]
    public void Requires_at_least_one_database()
        => Assert.Throws<DomainException>(() => SyncData.Group([]));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_blank_database_names(string name)
        => Assert.Throws<DomainException>(() => SyncData.Group([name]));

    [Fact, Trait("Req", "RF082")]
    public void Each_secondary_gets_its_shipping_path()
    {
        var g = ReplicationGroup.Create(SyncData.Definition(secondaries: new()
        {
            [SyncData.Sql02] = @"\\SQL-02\bim-inbox", [SyncData.Sql03] = "/mnt/sql03-inbox"
        }), SyncData.Now);

        Assert.Equal(@"\\SQL-02\bim-inbox", g.Members.Single(m => m.ServerId == SyncData.Sql02).ShippingPath);
        Assert.Equal("/mnt/sql03-inbox", g.Members.Single(m => m.ServerId == SyncData.Sql03).ShippingPath);
        Assert.Null(g.Members.Single(m => m.Role == MemberRole.Primary).ShippingPath);
    }

    [Fact]
    public void Secondary_without_shipping_path_is_rejected()
        => Assert.Throws<DomainException>(() => ReplicationGroup.Create(SyncData.Definition(secondaries: new() { [SyncData.Sql02] = " " }), SyncData.Now));

    [Fact, Trait("Req", "RF092")]
    public void Pause_and_resume_are_idempotent()
    {
        var g = SyncData.Group();
        Assert.True(g.Pause(SyncData.Now));
        Assert.False(g.Pause(SyncData.Now));
        Assert.True(g.IsPaused);
        Assert.True(g.Resume(SyncData.Now));
        Assert.False(g.Resume(SyncData.Now));
        Assert.False(g.IsPaused);
    }

    [Fact]
    public void Finds_member_by_server()
    {
        var g = SyncData.Group();
        Assert.Equal(MemberRole.Primary, g.MemberFor(SyncData.Sql01)!.Role);
        Assert.Equal(MemberRole.Secondary, g.MemberFor(SyncData.Sql02)!.Role);
        Assert.Null(g.MemberFor(SyncData.Sql03));
    }
}

[Trait("Req", "RF089")]
public class ReplicaHealthTests
{
    private static readonly ReplicationGroup G = SyncData.Group();
    private static Guid Secondary => G.MemberFor(SyncData.Sql02)!.Id;

    private static ReplicaState Report(DateTimeOffset reportedAt, decimal? lsn = 100, int lagSeconds = 10, int pending = 0, string? block = null, string sqlState = "RESTORING")
        => ReplicaState.Create(G.Id, Secondary, SyncData.Sql02,
            new ReplicaReport("FiadoDigital", sqlState, lsn, lsn is null ? null : reportedAt.AddSeconds(-lagSeconds), pending, block, null), reportedAt);

    [Fact]
    public void Without_report_the_replica_is_initializing()
        => Assert.Equal(SynchronizationState.Initializing, ReplicaHealth.Evaluate(G, null, SyncData.Now).State);

    [Fact, Trait("Req", "RF083")]
    public void Before_the_full_restore_it_is_initializing()
        => Assert.Equal(SynchronizationState.Initializing, ReplicaHealth.Evaluate(G, Report(SyncData.Now, lsn: null), SyncData.Now).State);

    [Fact]
    public void Recent_restore_is_healthy_with_lag_and_recovery_point()
    {
        var s = ReplicaHealth.Evaluate(G, Report(SyncData.Now, lagSeconds: 12), SyncData.Now);
        Assert.Equal(SynchronizationState.Healthy, s.State);
        Assert.Equal(12, s.LagSeconds);
        Assert.Equal(SyncData.Now.AddSeconds(-12), s.RecoveryPoint);
    }

    [Fact]
    public void Pending_files_mean_synchronizing()
        => Assert.Equal(SynchronizationState.Synchronizing, ReplicaHealth.Evaluate(G, Report(SyncData.Now, pending: 3), SyncData.Now).State);

    [Theory, Trait("Req", "RF096")]
    [InlineData(121, SynchronizationState.Delayed)]
    [InlineData(601, SynchronizationState.Critical)]
    public void Lag_above_thresholds(int lag, SynchronizationState expected)
        => Assert.Equal(expected, ReplicaHealth.Evaluate(G, Report(SyncData.Now, lagSeconds: lag), SyncData.Now).State);

    [Fact, Trait("CT", "CT006")]
    public void Old_report_means_disconnected()
        => Assert.Equal(SynchronizationState.Disconnected,
            ReplicaHealth.Evaluate(G, Report(SyncData.Now.AddSeconds(-(3 * 30 + 31))), SyncData.Now).State);

    [Theory, Trait("CT", "CT009")]
    [InlineData(ReplicaBlockReasons.MissingLog)]
    [InlineData(ReplicaBlockReasons.RecoveryForkMismatch)]
    public void Broken_chain_is_critical(string reason)
        => Assert.Equal(SynchronizationState.Critical, ReplicaHealth.Evaluate(G, Report(SyncData.Now, block: reason), SyncData.Now).State);

    [Fact, Trait("Req", "RF097")]
    public void Online_database_on_secondary_is_failed()
        => Assert.Equal(SynchronizationState.Failed,
            ReplicaHealth.Evaluate(G, Report(SyncData.Now, block: ReplicaBlockReasons.DatabaseOnline, sqlState: "ONLINE"), SyncData.Now).State);

    [Fact, Trait("Req", "RF092")]
    public void Paused_group_reports_paused()
    {
        var g = SyncData.Group();
        g.Pause(SyncData.Now);
        var state = ReplicaState.Create(g.Id, g.MemberFor(SyncData.Sql02)!.Id, SyncData.Sql02,
            new ReplicaReport("FiadoDigital", "RESTORING", 1, SyncData.Now, 0, null, null), SyncData.Now);
        Assert.Equal(SynchronizationState.Paused, ReplicaHealth.Evaluate(g, state, SyncData.Now).State);
    }

    [Fact]
    public void Group_state_is_the_worst_replica()
    {
        Assert.Equal(SynchronizationState.Critical, ReplicaHealth.Worst([SynchronizationState.Healthy, SynchronizationState.Critical, SynchronizationState.Delayed]));
        Assert.Equal(SynchronizationState.Failed, ReplicaHealth.Worst([SynchronizationState.Critical, SynchronizationState.Failed]));
        Assert.Equal(SynchronizationState.Delayed, ReplicaHealth.Worst([SynchronizationState.Synchronizing, SynchronizationState.Delayed]));
        Assert.Equal(SynchronizationState.NotConfigured, ReplicaHealth.Worst([]));
    }

    [Fact]
    public void Report_update_keeps_identity_and_clips_text()
    {
        var s = Report(SyncData.Now);
        var id = s.Id;
        s.Apply(new ReplicaReport("FiadoDigital", "RESTORING", 200, SyncData.Now, 1, null, new string('x', 5000)), SyncData.Now.AddSeconds(5));
        Assert.Equal(id, s.Id);
        Assert.Equal(200, s.RestoredLsn);
        Assert.Equal(1000, s.LastError!.Length);
        Assert.Equal(SyncData.Now.AddSeconds(5), s.ReportedAt);
    }
}

[Trait("Req", "RF094")]
public class ReplicationOperationTests
{
    [Fact, Trait("CT", "CT010")]
    public void Idempotency_key_uses_backup_set_or_file()
    {
        var uuid = Guid.NewGuid();
        var a = ReplicationOperation.Create(Guid.NewGuid(), Guid.NewGuid(), "FiadoDigital", ReplicationOperationType.Restore, "a.trn", uuid, 1, 2, true, null, SyncData.Now, SyncData.Now);
        var b = ReplicationOperation.Create(Guid.NewGuid(), Guid.NewGuid(), "FiadoDigital", ReplicationOperationType.Rejected, "b.trn", null, null, null, false, "hash", SyncData.Now, SyncData.Now);
        Assert.Equal($"Restore:FiadoDigital:{uuid:N}", a.IdempotencyKey);
        Assert.Equal("Rejected:FiadoDigital:b.trn", b.IdempotencyKey);
    }
}

[Trait("Req", "RF079")]
public class ReplicationGroupEditTests
{
    [Fact]
    public void Changes_the_shipping_path_of_a_secondary()
    {
        var g = SyncData.Group();
        var m = g.MemberFor(SyncData.Sql02)!;
        Assert.True(g.ChangeShippingPath(m.Id, " /ship/sql02 ", SyncData.Now.AddMinutes(1)));
        Assert.Equal("/ship/sql02", m.ShippingPath);
        Assert.Equal(SyncData.Now.AddMinutes(1), g.UpdatedAt);
        Assert.False(g.ChangeShippingPath(m.Id, "/ship/sql02", SyncData.Now)); // idempotente
    }

    [Fact]
    public void Primary_has_no_shipping_path_to_change()
    {
        var g = SyncData.Group();
        Assert.Throws<DomainException>(() => g.ChangeShippingPath(g.PrimaryMemberId, "/ship/x", SyncData.Now));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Blank_shipping_path_is_rejected(string path)
    {
        var g = SyncData.Group();
        Assert.Throws<DomainException>(() => g.ChangeShippingPath(g.MemberFor(SyncData.Sql02)!.Id, path, SyncData.Now));
    }

    [Fact]
    public void Remove_requires_reason_and_marks_group()
    {
        var g = SyncData.Group();
        Assert.Throws<DomainException>(() => g.Remove(" ", SyncData.Now));
        g.Remove("pasta errada", SyncData.Now.AddMinutes(2));
        Assert.True(g.IsRemoved);
        Assert.Equal("pasta errada", g.RemovalReason);
        Assert.Throws<DomainException>(() => g.ChangeShippingPath(g.MemberFor(SyncData.Sql02)!.Id, "/x", SyncData.Now));
    }

    // Sprint 13 (SDD §23): envio direto entre agentes.
    [Fact]
    public void Agent_endpoint_switches_the_member_to_direct_shipping()
    {
        var g = SyncData.Group();
        var m = g.MemberFor(SyncData.Sql02)!;
        Assert.Null(m.AgentEndpoint);
        Assert.True(g.ChangeShippingPath(m.Id, "/ship/inbox", SyncData.Now.AddMinutes(1), " agent02:8444 "));
        Assert.Equal("agent02:8444", m.AgentEndpoint);
        Assert.Equal("/ship/inbox", m.ShippingPath);
        Assert.False(g.ChangeShippingPath(m.Id, "/ship/inbox", SyncData.Now, "agent02:8444")); // idempotente
        Assert.True(g.ChangeShippingPath(m.Id, "/ship/inbox", SyncData.Now, null)); // volta para a pasta compartilhada
        Assert.Null(m.AgentEndpoint);
    }

    [Theory]
    [InlineData("agent02")]
    [InlineData("agent02:0")]
    [InlineData("agent 02:8444")]
    [InlineData("\\\\x\\y:8444")]
    public void Invalid_agent_endpoint_is_rejected(string endpoint)
    {
        var g = SyncData.Group();
        Assert.Throws<DomainException>(() => g.ChangeShippingPath(g.MemberFor(SyncData.Sql02)!.Id, "/ship/inbox", SyncData.Now, endpoint));
    }

    [Fact]
    public void Failover_settings_record_agent_endpoints_for_any_member()
    {
        var g = SyncData.Group();
        g.ConfigureFailover(new Dictionary<Guid, string> { [SyncData.Sql01] = "sql01:1433", [SyncData.Sql02] = "sql02:1433" }, [],
            SyncData.Now, new Dictionary<Guid, string?> { [SyncData.Sql01] = "agent01:8444", [SyncData.Sql02] = "agent02:8444" });
        Assert.Equal("agent01:8444", g.MemberFor(SyncData.Sql01)!.AgentEndpoint);
        Assert.Equal("agent02:8444", g.MemberFor(SyncData.Sql02)!.AgentEndpoint);
        Assert.Throws<DomainException>(() => g.ConfigureFailover(new Dictionary<Guid, string>(), [], SyncData.Now,
            new Dictionary<Guid, string?> { [Guid.NewGuid()] = "x:8444" }));
    }

    [Fact]
    public void Group_can_be_created_with_direct_shipping()
    {
        var d = new ReplicationGroupDefinition(Guid.NewGuid(), "G", SyncData.Sql01, [SyncData.Sql02], 10, new LagThresholds(120, 600),
            FailoverMode.Manual, ["LabDb"], new Dictionary<Guid, string> { [SyncData.Sql02] = "/ship/inbox" },
            new Dictionary<Guid, string?> { [SyncData.Sql02] = "agent02:8444" });
        var g = ReplicationGroup.Create(d, SyncData.Now);
        Assert.Equal("agent02:8444", g.MemberFor(SyncData.Sql02)!.AgentEndpoint);
    }

    [Fact]
    public void Direct_shipping_does_not_need_a_shared_folder()
    {
        // O receptor grava na pasta de entrada configurada no próprio agente do secundário (SDD §23.2, D17).
        var g = SyncData.Group();
        var m = g.MemberFor(SyncData.Sql02)!;
        Assert.True(g.ChangeShippingPath(m.Id, "", SyncData.Now, "agent02:8444"));
        Assert.Null(m.ShippingPath);
        Assert.Throws<DomainException>(() => g.ChangeShippingPath(m.Id, "", SyncData.Now, null));

        var d = new ReplicationGroupDefinition(Guid.NewGuid(), "G", SyncData.Sql01, [SyncData.Sql02], 10, new LagThresholds(120, 600),
            FailoverMode.Manual, ["LabDb"], new Dictionary<Guid, string>(), new Dictionary<Guid, string?> { [SyncData.Sql02] = "agent02:8444" });
        Assert.Null(ReplicationGroup.Create(d, SyncData.Now).MemberFor(SyncData.Sql02)!.ShippingPath);
    }
}
