using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Failover;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>Auto-isolamento do primário de um grupo automático (SDD §22.1, barreira 2; §22.5).</summary>
[Trait("Req", "RF102")]
public sealed class SelfFenceTests : IDisposable
{
    private readonly string _state = Files.TempDir();
    private readonly FakeSyncGateway _gateway = new();
    private readonly FakeShippingSource _source = new();
    private readonly FakeProbe _peers = new();
    private readonly FakeFailoverSql _sql = new();
    private readonly FencedDatabases _fenced = new();
    private DateTimeOffset _now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Group = Guid.NewGuid();

    public SelfFenceTests() => _sql.Databases["LabDb"] = new DatabaseStatus("ONLINE", false, "MULTI_USER");
    public void Dispose() { try { Directory.Delete(_state, true); } catch (IOException) { } }

    private SyncAgentLoop Loop() => new(_source, new BackupShipper(), null, _state, null, _peers, _sql, _fenced, () => _now);

    private static SyncAssignment Primary(bool automatic = true, bool fenceRequested = false)
        => new(Group, "G", "Primary", ["LabDb"], ["/ship/sql02"], false, 10, 1, "sql01:1433", automatic, fenceRequested, ["sql02:1433"]);

    [Fact]
    public async Task Fences_when_the_bim_asks_and_reports_it()
    {
        _gateway.Assignments = [Primary(fenceRequested: true)];
        await Loop().RunOnceAsync(_gateway, default);

        Assert.Contains("readonly:LabDb", _sql.Calls);
        Assert.True(_fenced.Contains("LabDb"));
        Assert.Contains(_gateway.Reports, r => r.SelfFenced == true);
    }

    [Fact]
    public void Bim_waits_well_beyond_the_agent_lease()
    {
        // No laboratório, com a rede cortada, o ciclo do agente atrasou 45 s além do arrendamento (timeouts de gRPC e das sondas).
        // O BIM só promove um primário calado depois de o agente ter tido folga para se isolar.
        Assert.True(Bonomi.BIM.Domain.Failover.AutomaticFailoverDecider.SilenceBeforePromotion - SyncAgentLoop.Lease >= TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task Cycle_without_the_bim_does_not_wait_on_reports_that_would_fail()
    {
        // Laboratório (§22.8): com a rede cortada, cada relatório esperava o timeout do gRPC e o ciclo passava de um minuto,
        // atrasando a checagem do arrendamento. Sem atribuição fresca, o ciclo não tenta falar com o BIM de novo.
        _gateway.Assignments = [Primary()];
        var loop = Loop();
        await loop.RunOnceAsync(_gateway, default);
        var before = _gateway.ReportAttempts;

        _gateway.Down = true;
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(before, _gateway.ReportAttempts);
    }

    [Fact]
    public async Task Isolated_primary_fences_itself_after_the_lease()
    {
        _gateway.Assignments = [Primary()];
        var loop = Loop();
        await loop.RunOnceAsync(_gateway, default); // contato com o BIM

        _gateway.Down = true;
        _peers.Reachable = false;
        _now = _now.AddSeconds(25);
        await loop.RunOnceAsync(_gateway, default);
        Assert.DoesNotContain("readonly:LabDb", _sql.Calls); // ainda dentro do arrendamento (30 s)

        _now = _now.AddSeconds(10);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Contains("readonly:LabDb", _sql.Calls);
        Assert.Contains("sql02:1433", _peers.Endpoints);
    }

    [Fact]
    public async Task Bim_down_alone_does_not_fence_when_a_secondary_answers()
    {
        _gateway.Assignments = [Primary()];
        var loop = Loop();
        await loop.RunOnceAsync(_gateway, default);
        _gateway.Down = true;
        _peers.Reachable = true;
        _now = _now.AddMinutes(10);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Empty(_sql.Calls);
        Assert.False(_fenced.Contains("LabDb"));
    }

    [Fact]
    public async Task Manual_group_never_self_fences()
    {
        _gateway.Assignments = [Primary(automatic: false)];
        var loop = Loop();
        await loop.RunOnceAsync(_gateway, default);
        _gateway.Down = true;
        _peers.Reachable = false;
        _now = _now.AddMinutes(10);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Empty(_sql.Calls);
    }

    [Fact]
    public async Task False_alarm_returns_the_database_to_read_write()
    {
        _gateway.Assignments = [Primary(fenceRequested: true)];
        var loop = Loop();
        await loop.RunOnceAsync(_gateway, default);
        _gateway.Reports.Clear();

        _gateway.Assignments = [Primary(fenceRequested: false)];
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(["readonly:LabDb", "readwrite:LabDb"], _sql.Calls);
        Assert.False(_fenced.Contains("LabDb"));
        Assert.Contains(_gateway.Reports, r => r.SelfFenced == false);
    }

    [Fact]
    public async Task Fence_waits_for_sql_to_come_back()
    {
        _gateway.Assignments = [Primary(fenceRequested: true)];
        _sql.Reachable = false;
        var loop = Loop();
        await loop.RunOnceAsync(_gateway, default);
        Assert.Empty(_sql.Calls);
        Assert.True(_fenced.Contains("LabDb")); // sem envio nem backup enquanto isso
        Assert.Contains(_gateway.Reports, r => r.SelfFenced == true);

        _sql.Reachable = true;
        await loop.RunOnceAsync(_gateway, default);
        Assert.Contains("readonly:LabDb", _sql.Calls);
    }
}
