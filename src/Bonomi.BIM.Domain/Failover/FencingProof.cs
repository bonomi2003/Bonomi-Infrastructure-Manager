namespace Bonomi.BIM.Domain.Failover;

public enum FencingMethod
{
    ProviderPowerOff,
    NetworkIsolationVerified,
    SqlServiceStoppedAndFirewalled,
    HeartbeatLoss,
    DnsChange,
    DistributedLock,
    /// <summary>Troca planejada: BACKUP LOG ... WITH NORECOVERY deixa o banco RESTORING (SDD §16.3).</summary>
    TailLogBackupNoRecovery,
    /// <summary>Failover automático: o primário se isolou sozinho (confirmado) ou o arrendamento venceu (SDD §22.1).</summary>
    LeaseSelfFence
}

/// <summary>Prova de isolamento do antigo primário (RF106).</summary>
public sealed record FencingProof(Guid MemberId, FencingMethod Method, bool Confirmed, long Generation, DateTimeOffset ConfirmedAt)
{
    /// <summary>Heartbeat, DNS ou lock distribuído não impedem gravações por conexões existentes (seção 8.4).</summary>
    public static bool IsAccepted(FencingMethod method) => method is
        FencingMethod.ProviderPowerOff or FencingMethod.NetworkIsolationVerified or FencingMethod.SqlServiceStoppedAndFirewalled
        or FencingMethod.TailLogBackupNoRecovery;
}
