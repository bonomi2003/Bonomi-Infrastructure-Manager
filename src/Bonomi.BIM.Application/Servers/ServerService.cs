using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Agents;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Common;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.Application.Servers;

/// <summary>Casos de uso de servidores e agentes (MOD-02, MOD-03, US001, US002).</summary>
public sealed class ServerService(
    IServerRepository repository, IAuditLog audit, IClock clock, IAgentCertificateAuthority? certificateAuthority = null,
    IAgentCommandRepository? commands = null, IRealtimeNotifier? notifier = null,
    Environments.IEnvironmentDirectory? environments = null, IServerUsage? usage = null)
{
    private readonly IRealtimeNotifier _notifier = notifier ?? NullRealtimeNotifier.Instance;

    public const int HeartbeatIntervalSeconds = 10;
    private static readonly CommunicationThresholds Thresholds = CommunicationThresholds.Default;

    public async Task<RegisterServerResponse> RegisterAsync(CreateServerRequest r, Actor actor, CancellationToken ct)
    {
        if (environments is not null && r.EnvironmentId != Guid.Empty) await environments.EnsureExistsAsync(r.EnvironmentId, ct);
        var now = clock.UtcNow;
        var (server, token) = Server.Register(new ServerRegistration(
            r.Name, r.Hostname ?? "", r.PrivateIp, r.PublicIp, r.EnvironmentId, r.Provider, r.Datacenter, r.Purpose), now);

        await repository.AddAsync(server, ct);
        await Audit(actor, "server.register", $"server/{server.Id}", "Success", $"name={server.Name}", ct);
        await repository.SaveChangesAsync(ct);

        var dto = ToDto(server, null, now);
        await _notifier.ServerChangedAsync(dto, ct);
        return new RegisterServerResponse(dto, token, server.EnrollmentToken!.ExpiresAt);
    }

    public async Task<EnrollAgentResponse> EnrollAgentAsync(EnrollAgentRequest r, string origin, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var server = await repository.GetAsync(r.ServerId, ct);
        var actor = new Actor("agent-enrollment", origin);
        if (server is null)
        {
            await Audit(actor, "agent.enroll", $"server/{r.ServerId}", "Denied", "servidor inexistente", ct);
            await repository.SaveChangesAsync(ct);
            throw new DomainException("Token de instalação inválido, expirado ou já utilizado.");
        }

        if (!server.CanEnroll(r.EnrollmentToken, now))
        {
            await Audit(actor, "agent.enroll", $"server/{server.Id}", "Denied", "token inválido", ct);
            await repository.SaveChangesAsync(ct);
            throw new DomainException("Token de instalação inválido, expirado ou já utilizado.");
        }

        // O certificado é emitido antes de consumir o token: CSR inválido não queima o token.
        var agentId = Guid.CreateVersion7(now);
        IssuedCertificate? certificate = null;
        if (!string.IsNullOrWhiteSpace(r.CsrPem))
        {
            if (certificateAuthority is null) throw new DomainException("Emissão de certificados indisponível.");
            certificate = certificateAuthority.IssueAgentCertificate(r.CsrPem, agentId, now);
        }

        var credential = server.EnrollAgent(r.EnrollmentToken, r.AgentVersion, now, agentId);
        if (certificate is not null) server.BindAgentCertificate(certificate.Thumbprint, certificate.NotAfter, now);

        await Audit(actor, "agent.enroll", $"server/{server.Id}", "Success",
            $"agent={agentId} version={r.AgentVersion} mtls={(certificate is not null).ToString().ToLowerInvariant()}", ct);
        await repository.SaveChangesAsync(ct);
        return new EnrollAgentResponse(agentId, credential, HeartbeatIntervalSeconds,
            certificate?.CertificatePem, certificate is null ? null : certificateAuthority!.CaCertificatePem, certificate?.NotAfter);
    }

    /// <summary>Heartbeat pelo canal gRPC mTLS: autenticado pelo thumbprint do certificado de cliente.</summary>
    public async Task<HeartbeatResponse> RecordHeartbeatByCertificateAsync(Guid agentId, string thumbprint, HeartbeatRequest r, CancellationToken ct)
    {
        var server = await AuthenticateCertificateAsync(agentId, thumbprint, ct);
        return await RecordHeartbeatAsync(server, r, ct);
    }

    /// <summary>Rotação do certificado do agente, autenticada pelo certificado vigente.</summary>
    public async Task<IssuedCertificate> RenewCertificateAsync(Guid agentId, string currentThumbprint, string csrPem, CancellationToken ct)
    {
        if (certificateAuthority is null) throw new DomainException("Emissão de certificados indisponível.");
        var now = clock.UtcNow;
        var server = await AuthenticateCertificateAsync(agentId, currentThumbprint, ct);
        var issued = certificateAuthority.IssueAgentCertificate(csrPem, agentId, now);
        server.BindAgentCertificate(issued.Thumbprint, issued.NotAfter, now);
        await Audit(new Actor($"agent/{agentId}", "mtls"), "agent.certificate.renew", $"agent/{agentId}", "Success", $"expira={issued.NotAfter:O}", ct);
        await repository.SaveChangesAsync(ct);
        return issued;
    }

    public async Task<HeartbeatResponse> RecordHeartbeatAsync(Guid agentId, string credential, HeartbeatRequest r, CancellationToken ct)
        => await RecordHeartbeatAsync(await AuthenticateAgentAsync(agentId, credential, ct), r, ct);

    private async Task<HeartbeatResponse> RecordHeartbeatAsync(Server server, HeartbeatRequest r, CancellationToken ct)
    {
        var now = clock.UtcNow;

        server.RecordHeartbeat(new Heartbeat(r.OperatingSystem, r.CpuCount, r.MemoryBytes, r.StorageBytes, r.AgentVersion), now);
        ServerMetricSample? sample = null;
        if (r.Metrics is { } m)
        {
            var collectedAt = m.CollectedAt is { } c && c >= now.AddHours(-24) && c <= now.AddMinutes(1) ? c : now;
            sample = new ServerMetricSample(Guid.CreateVersion7(now), server.Id, collectedAt,
                Clamp(m.CpuPercent), Clamp(m.MemoryPercent), Clamp(m.DiskPercent), m.NetworkInBytesPerSec, m.NetworkOutBytesPerSec);
            await repository.AddMetricAsync(sample, ct);
        }
        await repository.SaveChangesAsync(ct);
        var pending = commands is null ? 0 : await commands.CountPendingAsync(server.Agent!.Id, now, ct);
        await _notifier.ServerChangedAsync(ToDto(server, sample ?? (await repository.GetRecentMetricsAsync(server.Id, 1, ct)).FirstOrDefault(), now), ct);
        return new HeartbeatResponse(now, pending);
    }

    public async Task RevokeAgentAsync(Guid agentId, string reason, Actor actor, CancellationToken ct)
    {
        var server = await repository.GetByAgentIdAsync(agentId, ct) ?? throw new NotFoundException("Agente não encontrado.");
        server.RevokeAgent(reason, clock.UtcNow);
        await Audit(actor, "agent.revoke", $"agent/{agentId}", "Success", reason, ct);
        await repository.SaveChangesAsync(ct);
        await NotifyAsync(server, ct);
    }

    public async Task<ServerDto> UpdateAsync(Guid serverId, CreateServerRequest r, Actor actor, CancellationToken ct)
    {
        var server = await repository.GetAsync(serverId, ct);
        if (server is null || server.IsRemoved) throw new NotFoundException("Servidor não encontrado.");
        if (environments is not null && r.EnvironmentId != Guid.Empty && r.EnvironmentId != server.EnvironmentId)
            await environments.EnsureExistsAsync(r.EnvironmentId, ct);
        var before = $"{server.Name} {server.PrivateIp} env={server.EnvironmentId}";
        server.Update(new ServerRegistration(r.Name, r.Hostname ?? "", r.PrivateIp, r.PublicIp, r.EnvironmentId, r.Provider, r.Datacenter, r.Purpose),
            clock.UtcNow);
        await Audit(actor, "server.update", $"server/{serverId}", "Success",
            $"antes: {before}; depois: {server.Name} {server.PrivateIp} env={server.EnvironmentId}", ct);
        await repository.SaveChangesAsync(ct);
        var dto = ToDto(server, (await repository.GetRecentMetricsAsync(server.Id, 1, ct)).FirstOrDefault(), clock.UtcNow);
        await _notifier.ServerChangedAsync(dto, ct);
        return dto;
    }

    /// <summary>Remoção lógica (histórico preservado). Bloqueada se o servidor participa de sincronização ou failover.</summary>
    public async Task RemoveAsync(Guid serverId, string reason, Actor actor, CancellationToken ct)
    {
        var server = await repository.GetAsync(serverId, ct);
        if (server is null || server.IsRemoved) throw new NotFoundException("Servidor não encontrado.");
        if (usage is not null && await usage.FindUsageAsync(serverId, ct) is { } inUse)
            throw new ConflictException($"{server.Name} está em uso ({inUse}). Remova-o de lá antes.");
        server.Remove(reason, clock.UtcNow);
        await Audit(actor, "server.remove", $"server/{serverId}", "Success", server.RemovalReason, ct);
        await repository.SaveChangesAsync(ct);
        await NotifyAsync(server, ct);
    }

    public async Task SetMaintenanceAsync(Guid serverId, bool enabled, Actor actor, CancellationToken ct)
    {
        var server = await repository.GetAsync(serverId, ct) ?? throw new NotFoundException("Servidor não encontrado.");
        server.SetMaintenance(enabled, clock.UtcNow);
        await Audit(actor, "server.maintenance", $"server/{serverId}", "Success", $"enabled={enabled}", ct);
        await repository.SaveChangesAsync(ct);
        await NotifyAsync(server, ct);
    }

    public async Task<ServerDto?> GetAsync(Guid id, CancellationToken ct)
    {
        var server = await repository.GetAsync(id, ct);
        if (server is null || server.IsRemoved) return null;
        var metric = (await repository.GetRecentMetricsAsync(id, 1, ct)).FirstOrDefault();
        return ToDto(server, metric, clock.UtcNow);
    }

    public async Task<IReadOnlyList<MetricsDto>> GetMetricsAsync(Guid serverId, int take, CancellationToken ct)
        => (await repository.GetRecentMetricsAsync(serverId, Math.Clamp(take, 1, 1000), ct))
            .Select(m => new MetricsDto(m.CpuPercent, m.MemoryPercent, m.DiskPercent, m.CollectedAt)).ToList();

    public async Task<PagedResult<ServerDto>> ListAsync(Guid? environmentId, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var now = clock.UtcNow;
        var items = await repository.ListAsync(environmentId, (page - 1) * pageSize, pageSize, ct);
        var total = await repository.CountAsync(environmentId, ct);
        var dtos = new List<ServerDto>(items.Count);
        foreach (var s in items)
            dtos.Add(ToDto(s, (await repository.GetRecentMetricsAsync(s.Id, 1, ct)).FirstOrDefault(), now));
        return new PagedResult<ServerDto>(dtos, total, page, pageSize);
    }

    public async Task<DashboardSummaryDto> GetDashboardSummaryAsync(Guid? environmentId, CancellationToken ct)
    {
        var all = await ListAsync(environmentId, 1, 200, ct);
        var s = all.Items;
        return new DashboardSummaryDto(
            all.Total,
            s.Count(x => x.Status == nameof(ServerStatus.Online)),
            s.Count(x => x.Status is nameof(ServerStatus.Offline) or nameof(ServerStatus.Unreachable)),
            s.Count(x => x.Status == nameof(ServerStatus.Pending)),
            s.Count(x => x.Status == nameof(ServerStatus.Maintenance)),
            s, clock.UtcNow);
    }

    private async Task<Server> AuthenticateAgentAsync(Guid agentId, string credential, CancellationToken ct)
    {
        var server = await repository.GetByAgentIdAsync(agentId, ct);
        if (server?.Agent is null || !server.Agent.VerifyCredential(credential))
            throw new UnauthorizedAgentException();
        return server;
    }

    private Task<Server> AuthenticateCertificateAsync(Guid agentId, string thumbprint, CancellationToken ct)
        => repository.AuthenticateCertificateAsync(agentId, thumbprint, clock.UtcNow, ct);

    private async Task NotifyAsync(Server server, CancellationToken ct)
        => await _notifier.ServerChangedAsync(
            ToDto(server, (await repository.GetRecentMetricsAsync(server.Id, 1, ct)).FirstOrDefault(), clock.UtcNow), ct);

    private Task Audit(Actor actor, string action, string target, string result, string? details, CancellationToken ct)
        => audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, action, target, result, details, clock.UtcNow), ct);

    private static double Clamp(double v) => double.IsFinite(v) ? Math.Clamp(v, 0, 100) : 0;

    private static ServerDto ToDto(Server s, ServerMetricSample? m, DateTimeOffset now) => new(
        s.Id, s.Name, s.Hostname, s.PrivateIp, s.PublicIp, s.EnvironmentId, s.Provider, s.Datacenter, s.Purpose,
        s.OperatingSystem, s.CpuCount, s.MemoryBytes, s.StorageBytes, s.GetStatus(now, Thresholds).ToString(),
        s.LastHeartbeatAt, s.Agent?.Id, s.Agent?.Version, s.Agent?.IsRevoked ?? false,
        m is null ? null : new MetricsDto(m.CpuPercent, m.MemoryPercent, m.DiskPercent, m.CollectedAt));
}
