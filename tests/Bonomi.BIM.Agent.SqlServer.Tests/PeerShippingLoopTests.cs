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

    private SyncAgentLoop Loop(IPeerShipper? peers, TimeSpan? shipWait = null)
        => new(_source, new BackupShipper(), null, _state, null, peerShipper: peers, shipWait: shipWait);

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

    [Fact] // SDD §37, D72: o completo inicial do Malta (200 MB) segurava o envio para o SRV-2 e o atraso dele subia.
    public async Task A_slow_secondary_never_holds_the_others_back()
    {
        var slow = new ShippingTarget(Guid.NewGuid(), null, "malta:8444", Guid.NewGuid(), "TH4");
        var fast = new ShippingTarget(Guid.NewGuid(), null, "srv2:8444", Guid.NewGuid(), "TH2");
        _gateway.Assignments = [Primary(slow, fast)];
        _source.Backups["LabDb"] = [];
        var peers = new GatedPeerShipper("malta:8444");
        var loop = Loop(peers, TimeSpan.FromMilliseconds(200));

        await loop.RunOnceAsync(_gateway, default);
        await loop.RunOnceAsync(_gateway, default);
        await loop.RunOnceAsync(_gateway, default);

        // O rápido segue a cada ciclo; o lento continua o envio em andamento, sem ser repetido nem esperado.
        Assert.Equal(3, peers.Calls.Count(c => c == "srv2:8444"));
        Assert.Equal(1, peers.Calls.Count(c => c == "malta:8444"));

        peers.Release();
        await Task.Delay(100);
        await loop.RunOnceAsync(_gateway, default);
        Assert.Equal(2, peers.Calls.Count(c => c == "malta:8444"));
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

/// <summary>Envio que fica preso num destino até <see cref="Release"/>, como um completo grande por um link lento.</summary>
internal sealed class GatedPeerShipper(string slowEndpoint) : IPeerShipper
{
    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public System.Collections.Concurrent.ConcurrentQueue<string> Calls { get; } = new();
    public void Release() => _gate.TrySetResult();
    public async Task<ShipResult> ShipAsync(ShippingTarget target, SyncAssignment assignment, string database, IReadOnlyList<ShippableBackup> backups, CancellationToken ct)
    {
        Calls.Enqueue(target.AgentEndpoint!);
        if (target.AgentEndpoint == slowEndpoint) await _gate.Task.WaitAsync(ct);
        return new ShipResult(0, null);
    }
}
