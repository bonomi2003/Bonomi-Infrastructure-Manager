using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Agent.Metrics;
using Bonomi.BIM.Agent.Queue;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Tests;

public sealed class HeartbeatServiceTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"bim-hb-{Guid.NewGuid()}.db");

    private sealed class FakeClient : IBimClient
    {
        public bool Online { get; set; } = true;
        public List<HeartbeatRequest> Sent { get; } = new();
        public Task<EnrollAgentResponse> EnrollAsync(EnrollAgentRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<HeartbeatResponse> SendHeartbeatAsync(AgentIdentity identity, HeartbeatRequest request, CancellationToken ct)
        {
            if (!Online) throw new HttpRequestException("BIM central indisponível");
            Sent.Add(request);
            return Task.FromResult(new HeartbeatResponse(DateTimeOffset.UtcNow, 0));
        }
    }

    private sealed class FixedCollector : IMetricsCollector
    {
        private int _n;
        public Task<SystemSnapshot> CollectAsync(CancellationToken ct)
            => Task.FromResult(new SystemSnapshot("Linux", 2, 8_000_000_000, 80_000_000_000, new MetricsPayload(++_n, 30, 40, 0, 0)));
    }

    private static readonly AgentIdentity Identity = new(Guid.NewGuid(), "cred");

    [Fact, Trait("Req", "CT011")]
    public async Task When_central_is_down_heartbeats_are_queued_locally_then_flushed_in_order()
    {
        var client = new FakeClient { Online = false };
        using var queue = new SqliteLocalQueue(_path);
        var svc = new HeartbeatSender(new FixedCollector(), queue, "1.0.0");
        var transport = new RestHeartbeatTransport(client, Identity);

        await svc.SendOnceAsync(transport, default);
        await svc.SendOnceAsync(transport, default);
        Assert.Equal(2, await queue.CountAsync(default));
        Assert.Empty(client.Sent);

        client.Online = true;
        await svc.SendOnceAsync(transport, default);

        Assert.Equal(0, await queue.CountAsync(default));
        Assert.Equal(new double[] { 1, 2, 3 }, client.Sent.Select(h => h.Metrics!.CpuPercent));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_path)) File.Delete(_path);
    }
}
