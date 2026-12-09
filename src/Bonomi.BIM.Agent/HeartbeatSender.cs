using System.Text.Json;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Agent.Metrics;
using Bonomi.BIM.Agent.Queue;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent;

/// <summary>
/// Envia heartbeat + métricas. Se o BIM central estiver fora, guarda na fila local e reenvia em ordem
/// quando a comunicação voltar (RF026, RF030, CT011).
/// </summary>
public sealed class HeartbeatSender(IBimClient client, IMetricsCollector collector, ILocalQueue queue, string agentVersion)
{
    public async Task SendOnceAsync(AgentIdentity identity, CancellationToken ct)
    {
        var s = await collector.CollectAsync(ct);
        var heartbeat = new HeartbeatRequest(s.OperatingSystem, s.CpuCount, s.MemoryBytes, s.StorageBytes, agentVersion, s.Metrics);
        await queue.EnqueueAsync(SqliteLocalQueue.HeartbeatKind, JsonSerializer.Serialize(heartbeat), ct);
        await FlushAsync(identity, ct);
    }

    private async Task FlushAsync(AgentIdentity identity, CancellationToken ct)
    {
        while (true)
        {
            var batch = await queue.PeekAsync(100, ct);
            if (batch.Count == 0) return;
            foreach (var m in batch.Where(m => m.Kind == SqliteLocalQueue.HeartbeatKind))
            {
                try
                {
                    await client.SendHeartbeatAsync(identity, JsonSerializer.Deserialize<HeartbeatRequest>(m.Payload)!, ct);
                }
                catch (HttpRequestException)
                {
                    return; // central indisponível: mantém na fila
                }
                await queue.AckAsync(m.Id, ct);
            }
            if (batch.All(m => m.Kind != SqliteLocalQueue.HeartbeatKind)) return;
        }
    }
}
