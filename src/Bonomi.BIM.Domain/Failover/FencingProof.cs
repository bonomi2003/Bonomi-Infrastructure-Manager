namespace Bonomi.BIM.Domain.Failover;

public enum FencingMethod
{
    ProviderPowerOff,
    NetworkIsolationVerified,
    SqlServiceStoppedAndFirewalled,
    HeartbeatLoss,
    DnsChange,
    DistributedLock
}

/// <summary>Prova de isolamento do antigo primário (RF106).</summary>
public sealed record FencingProof(Guid MemberId, FencingMethod Method, bool Confirmed, long Generation, DateTimeOffset ConfirmedAt)
{
    /// <summary>Heartbeat, DNS ou lock distribuído não impedem gravações por conexões existentes (seção 8.4).</summary>
    public static bool IsAccepted(FencingMethod method) => method is
        FencingMethod.ProviderPowerOff or FencingMethod.NetworkIsolationVerified or FencingMethod.SqlServiceStoppedAndFirewalled;
}
