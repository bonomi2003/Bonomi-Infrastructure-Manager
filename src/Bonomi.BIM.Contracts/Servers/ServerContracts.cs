namespace Bonomi.BIM.Contracts.Servers;

public sealed record CreateServerRequest(
    string Name, string? Hostname, string PrivateIp, string? PublicIp, Guid EnvironmentId,
    string? Provider, string? Datacenter, string? Purpose);

public sealed record MetricsDto(double CpuPercent, double MemoryPercent, double DiskPercent, DateTimeOffset CollectedAt);

public sealed record ServerDto(
    Guid Id, string Name, string Hostname, string PrivateIp, string? PublicIp, Guid EnvironmentId,
    string? Provider, string? Datacenter, string? Purpose, string? OperatingSystem, int? CpuCount,
    long? MemoryBytes, long? StorageBytes, string Status, DateTimeOffset? LastHeartbeatAt,
    Guid? AgentId, string? AgentVersion, bool AgentRevoked, MetricsDto? Metrics);

/// <summary>AgentGatewayUrl: endereço do canal mTLS dos agentes para o comando de instalação (SDD §29, D54).</summary>
public sealed record RegisterServerResponse(ServerDto Server, string EnrollmentToken, DateTimeOffset EnrollmentTokenExpiresAt, string? AgentGatewayUrl = null);

public sealed record MaintenanceRequest(bool Enabled);

public sealed record DashboardSummaryDto(
    int ServersTotal, int ServersOnline, int ServersOffline, int ServersPending, int ServersMaintenance,
    IReadOnlyList<ServerDto> Servers, DateTimeOffset GeneratedAt, int ContainersRunning = 0, int ContainersStopped = 0);
