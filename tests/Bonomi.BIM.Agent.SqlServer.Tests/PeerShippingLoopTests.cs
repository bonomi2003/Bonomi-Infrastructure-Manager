using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>O primário escolhe o envio por destino: direto ao agente quando há endpoint, pela pasta quando não há (SDD §23.2, D19).</summary>
[Trait("Req", "RF085")]
public sealed class PeerShippingLoopTests : IDisposable
{
    private readonly string _state = Files.TempDir();
    private readonly string _folder = Files.TempDir();
    private readonly FakeSyncGateway _gateway = new();
    private readonly FakeShippingSource _source = new();
    private readonly FakePeerShipper _peers = new();
    private static readonly Guid Group = Guid.NewGuid();

    public void Dispose()
    {
        foreach (var d in new[] { _state, _folder }) try { Directory.Delete(d, true); } catch (IOException) { }
    }

    private SyncAgentLoop Loop(IPeerShipper? peers) => new(_source, new BackupShipper(), null, _state, null, peerShipper: peers);

    private SyncAssignment Primary(params ShippingTarget[] targets)
        => new(Group, "LAB", "Primary", ["LabDb"], targets.Where(t => t.AgentEndpoint is null).Select(t => t.ShippingPath!).ToList(), false, 10, 4,
            Targets: targets);

    [Fact]
    public async Task Direct_target_goes_through_the_peer_shipper_and_folder_target_through_the_folder()
    {
        var direct = new ShippingTarget(Guid.NewGuid(), null, "agent02:8444", Guid.NewGuid(), "TH");
        var folder = new ShippingTarget(Guid.NewGuid(), _folder, null, null, null);
        _gateway.Assignments = [Primary(direct, folder)];
        var file = Path.Combine(_state, "a.trn");
        await File.WriteAllBytesAsync(file, [1, 2, 3]);
        _source.Backups["LabDb"] = [new ShippableBackup(new BackupManifest(1, "LabDb", "TransactionLog", "a.trn", 3,
            "039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81", Guid.NewGuid(), 1, 2, 1, Guid.NewGuid(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), file)];

        await Loop(_peers).RunOnceAsync(_gateway, default);

        var call = Assert.Single(_peers.Calls);
        Assert.Equal(direct, call.Target);
        Assert.Equal(4, call.Generation);
        Assert.Equal("LabDb", call.Database);
        Assert.True(File.Exists(Path.Combine(_folder, "LabDb", "a.trn.json")));
    }

    [Fact]
    public async Task Direct_target_without_a_receiver_certificate_is_reported_not_attempted()
    {
        var loop = Loop(_peers);
        _gateway.Assignments = [Primary(new ShippingTarget(Guid.NewGuid(), null, "agent02:8444", null, null))];
        await loop.RunOnceAsync(_gateway, default);
        Assert.Empty(_peers.Calls);
        Assert.Contains(loop.LastShipErrors.Values, e => e!.Contains("certificado"));
    }

    [Fact]
    public async Task Exposes_the_current_assignments_to_the_receiver()
    {
        var loop = Loop(null);
        _gateway.Assignments = [Primary()];
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(Group, Assert.Single(loop.CurrentAssignments).GroupId);
    }
}

internal sealed class FakePeerShipper : IPeerShipper
{
    public List<(ShippingTarget Target, long Generation, string Database)> Calls { get; } = new();
    public Task<ShipResult> ShipAsync(ShippingTarget target, SyncAssignment assignment, string database, IReadOnlyList<ShippableBackup> backups, CancellationToken ct)
    {
        Calls.Add((target, assignment.Generation, database));
        return Task.FromResult(new ShipResult(backups.Count, null));
    }
}
