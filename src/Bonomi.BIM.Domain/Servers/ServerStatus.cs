namespace Bonomi.BIM.Domain.Servers;

public enum ServerStatus { Pending, Online, Unreachable, Offline, Maintenance }

/// <summary>Limites de "agente sem comunicação" (seção 10: alerta 30 s, crítico 60 s).</summary>
public sealed record CommunicationThresholds(TimeSpan Warning, TimeSpan Critical)
{
    public static CommunicationThresholds Default { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
}

public sealed record ServerRegistration(
    string Name, string Hostname, string PrivateIp, string? PublicIp, Guid EnvironmentId,
    string? Provider, string? Datacenter, string? Purpose);

public sealed record Heartbeat(string? OperatingSystem, int? CpuCount, long? MemoryBytes, long? StorageBytes, string? AgentVersion)
{
    public static Heartbeat Empty { get; } = new(null, null, null, null, null);
}
