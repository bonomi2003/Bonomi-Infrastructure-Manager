using Bonomi.BIM.Agent.Queue;

namespace Bonomi.BIM.Agent.Tests;

[Trait("Req", "RF030")]
public sealed class LocalQueueTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"bim-queue-{Guid.NewGuid()}.db");

    [Fact]
    public async Task Messages_are_returned_in_fifo_order_until_acknowledged()
    {
        using var q = new SqliteLocalQueue(_path);
        await q.EnqueueAsync("heartbeat", "{\"n\":1}", default);
        await q.EnqueueAsync("heartbeat", "{\"n\":2}", default);

        var batch = await q.PeekAsync(10, default);
        Assert.Equal(new[] { "{\"n\":1}", "{\"n\":2}" }, batch.Select(m => m.Payload));

        await q.AckAsync(batch[0].Id, default);
        Assert.Single(await q.PeekAsync(10, default));
        Assert.Equal(1, await q.CountAsync(default));
    }

    [Fact, Trait("Req", "CT012")]
    public async Task Pending_messages_survive_agent_restart()
    {
        using (var q = new SqliteLocalQueue(_path))
            await q.EnqueueAsync("result", "{\"op\":\"backup\"}", default);

        using var reopened = new SqliteLocalQueue(_path);
        var pending = await reopened.PeekAsync(10, default);
        Assert.Equal("result", Assert.Single(pending).Kind);
    }

    [Fact]
    public async Task Queue_is_bounded_dropping_oldest_heartbeats_first()
    {
        using var q = new SqliteLocalQueue(_path, maxItems: 3);
        await q.EnqueueAsync("result", "r", default);
        for (var i = 0; i < 5; i++) await q.EnqueueAsync("heartbeat", $"h{i}", default);

        var all = await q.PeekAsync(10, default);
        Assert.Equal(3, all.Count);
        Assert.Contains(all, m => m.Kind == "result"); // resultados de operação nunca são descartados
        Assert.Equal("h4", all[^1].Payload);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_path)) File.Delete(_path);
    }
}
