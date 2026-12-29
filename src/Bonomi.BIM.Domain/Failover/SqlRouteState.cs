using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.Domain.Failover;

/// <summary>Ready: encaminhando para o primário atual. Waiting: rota nova ainda não aplicada. Failed: porta fechada. Offline: sem notícia.</summary>
public enum SqlRouteHealth { Ready, Waiting, Failed, Offline }

/// <summary>Último estado do endereço SQL fixo de um grupo em um servidor de aplicação (SDD §41). Um por (grupo, servidor).</summary>
public sealed class SqlRouteState
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    private SqlRouteState() { }

    public Guid Id { get; private set; }
    public Guid GroupId { get; private set; }
    public Guid ServerId { get; private set; }
    public long Generation { get; private set; }
    public int Port { get; private set; }
    public string? Endpoint { get; private set; }
    public bool Listening { get; private set; }
    public string? Error { get; private set; }
    public int ActiveConnections { get; private set; }
    /// <summary>Endpoints SQL do grupo que este servidor não alcança (D90).</summary>
    public List<string> Unreachable { get; private set; } = [];
    public DateTimeOffset ReportedAt { get; private set; }

    public static SqlRouteState Create(Guid groupId, Guid serverId, DateTimeOffset now)
        => new() { Id = Guid.CreateVersion7(now), GroupId = groupId, ServerId = serverId, ReportedAt = now };

    /// <summary>Devolve true se mudou algo além do horário e do número de conexões.</summary>
    public bool Apply(long generation, int port, string? endpoint, bool listening, string? error, int activeConnections,
        IReadOnlyList<string> unreachable, DateTimeOffset now)
    {
        var clipped = error?.Length > 500 ? error[..500] : error;
        var target = endpoint?.Length > 255 ? endpoint[..255] : endpoint;
        var changed = Generation != generation || Port != port || Endpoint != target || Listening != listening || Error != clipped
            || !Unreachable.SequenceEqual(unreachable);
        Generation = generation;
        Port = port;
        Endpoint = target;
        Listening = listening;
        Error = clipped;
        ActiveConnections = Math.Max(0, activeConnections);
        if (!Unreachable.SequenceEqual(unreachable)) Unreachable = unreachable.ToList();
        ReportedAt = now;
        return changed;
    }

    public static SqlRouteHealth Evaluate(ReplicationGroup g, SqlRouteState? s, DateTimeOffset now)
        => s is null || now - s.ReportedAt > MaxAge ? SqlRouteHealth.Offline
            : s.Generation != g.Generation || s.Endpoint != g.WriteEndpoint || s.Port != g.SqlRoutingPort ? SqlRouteHealth.Waiting
            : s.Listening ? SqlRouteHealth.Ready : SqlRouteHealth.Failed;
}
