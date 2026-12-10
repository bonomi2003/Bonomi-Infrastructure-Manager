namespace Bonomi.BIM.Domain.Servers;

/// <summary>Servidor físico, VPS ou nuvem gerenciado pelo BIM (MOD-02).</summary>
public sealed class Server
{
    private Server() { }

    public Guid Id { get; private set; }
    public Guid EnvironmentId { get; private set; }
    public string Name { get; private set; } = "";
    public string Hostname { get; private set; } = "";
    public string PrivateIp { get; private set; } = "";
    public string? PublicIp { get; private set; }
    public string? Provider { get; private set; }
    public string? Datacenter { get; private set; }
    public string? Purpose { get; private set; }
    public string? OperatingSystem { get; private set; }
    public int? CpuCount { get; private set; }
    public long? MemoryBytes { get; private set; }
    public long? StorageBytes { get; private set; }
    public bool InMaintenance { get; private set; }
    public DateTimeOffset? LastHeartbeatAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public EnrollmentToken? EnrollmentToken { get; private set; }
    public ServerAgent? Agent { get; private set; }
    /// <summary>Remoção lógica: o histórico (auditoria, métricas, backups) continua referenciando o servidor.</summary>
    public DateTimeOffset? RemovedAt { get; private set; }
    public string? RemovalReason { get; private set; }
    public bool IsRemoved => RemovedAt is not null;

    public static readonly TimeSpan EnrollmentTokenValidity = TimeSpan.FromHours(24);

    public static (Server Server, string EnrollmentToken) Register(ServerRegistration r, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) throw new DomainException("Nome do servidor é obrigatório.");
        if (string.IsNullOrWhiteSpace(r.PrivateIp)) throw new DomainException("IP privado é obrigatório.");
        if (r.EnvironmentId == Guid.Empty) throw new DomainException("Ambiente é obrigatório.");

        var (token, plain) = EnrollmentToken.Issue(now, EnrollmentTokenValidity);
        var server = new Server
        {
            Id = Guid.CreateVersion7(now),
            EnvironmentId = r.EnvironmentId,
            Name = r.Name.Trim(),
            Hostname = string.IsNullOrWhiteSpace(r.Hostname) ? r.Name.Trim().ToLowerInvariant() : r.Hostname.Trim(),
            PrivateIp = r.PrivateIp.Trim(),
            PublicIp = r.PublicIp,
            Provider = r.Provider,
            Datacenter = r.Datacenter,
            Purpose = r.Purpose,
            EnrollmentToken = token,
            CreatedAt = now,
            UpdatedAt = now
        };
        return (server, plain);
    }

    /// <summary>Gera novo token de instalação (ex.: reinstalação do agente).</summary>
    public string RegenerateEnrollmentToken(DateTimeOffset now)
    {
        var (token, plain) = EnrollmentToken.Issue(now, EnrollmentTokenValidity);
        EnrollmentToken = token;
        UpdatedAt = now;
        return plain;
    }

    /// <summary>Troca o token temporário por uma identidade exclusiva de agente. Retorna a credencial (exibida uma única vez).</summary>
    public string EnrollAgent(string enrollmentToken, string agentVersion, DateTimeOffset now, Guid? agentId = null)
    {
        if (!CanEnroll(enrollmentToken, now))
            throw new DomainException("Token de instalação inválido, expirado ou já utilizado.");

        Agent?.Revoke("Substituído por novo registro.", now);
        var (agent, credential) = ServerAgent.Create(agentVersion, now, agentId);
        Agent = agent;
        EnrollmentToken = EnrollmentToken!.MarkUsed(now);
        UpdatedAt = now;
        return credential;
    }

    public bool CanEnroll(string enrollmentToken, DateTimeOffset now)
        => EnrollmentToken is not null && EnrollmentToken.IsValid(enrollmentToken, now);

    public void RecordHeartbeat(Heartbeat hb, DateTimeOffset now)
    {
        if (Agent is null) throw new DomainException("Servidor sem agente registrado.");
        if (Agent.IsRevoked) throw new DomainException("Agente revogado.");

        OperatingSystem = hb.OperatingSystem ?? OperatingSystem;
        CpuCount = hb.CpuCount ?? CpuCount;
        MemoryBytes = hb.MemoryBytes ?? MemoryBytes;
        StorageBytes = hb.StorageBytes ?? StorageBytes;
        if (!string.IsNullOrWhiteSpace(hb.AgentVersion)) Agent.UpdateVersion(hb.AgentVersion);
        LastHeartbeatAt = now;
        UpdatedAt = now;
    }

    /// <summary>Vincula (ou rotaciona) o certificado mTLS do agente.</summary>
    public void BindAgentCertificate(string thumbprint, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        if (Agent is null) throw new DomainException("Servidor sem agente registrado.");
        if (Agent.IsRevoked) throw new DomainException("Agente revogado.");
        if (string.IsNullOrWhiteSpace(thumbprint)) throw new DomainException("Thumbprint inválido.");
        Agent.BindCertificate(thumbprint, expiresAt);
        UpdatedAt = now;
    }

    public void RevokeAgent(string reason, DateTimeOffset now)
    {
        if (Agent is null) throw new DomainException("Servidor sem agente registrado.");
        Agent.Revoke(reason, now);
        UpdatedAt = now;
    }

    /// <summary>Edita os dados cadastrais. Agente, métricas e inventário não mudam.</summary>
    public void Update(ServerRegistration r, DateTimeOffset now)
    {
        if (IsRemoved) throw new DomainException("Servidor removido.");
        if (string.IsNullOrWhiteSpace(r.Name)) throw new DomainException("Nome do servidor é obrigatório.");
        if (string.IsNullOrWhiteSpace(r.PrivateIp)) throw new DomainException("IP privado é obrigatório.");
        if (r.EnvironmentId == Guid.Empty) throw new DomainException("Ambiente é obrigatório.");
        Name = r.Name.Trim();
        Hostname = string.IsNullOrWhiteSpace(r.Hostname) ? Name.ToLowerInvariant() : r.Hostname.Trim();
        PrivateIp = r.PrivateIp.Trim();
        PublicIp = string.IsNullOrWhiteSpace(r.PublicIp) ? null : r.PublicIp.Trim();
        EnvironmentId = r.EnvironmentId;
        Provider = r.Provider;
        Datacenter = r.Datacenter;
        Purpose = r.Purpose;
        UpdatedAt = now;
    }

    /// <summary>Remove o servidor: o agente é revogado e o token de instalação deixa de valer.</summary>
    public void Remove(string reason, DateTimeOffset now)
    {
        if (IsRemoved) return;
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new DomainException("Informe o motivo da remoção.");
        if (Agent is { IsRevoked: false }) Agent.Revoke($"servidor removido: {reason.Trim()}", now);
        EnrollmentToken = null;
        RemovedAt = now;
        RemovalReason = reason.Trim().Length > 500 ? reason.Trim()[..500] : reason.Trim();
        UpdatedAt = now;
    }

    public void SetMaintenance(bool enabled, DateTimeOffset now)
    {
        InMaintenance = enabled;
        UpdatedAt = now;
    }

    public ServerStatus GetStatus(DateTimeOffset now, CommunicationThresholds thresholds)
    {
        if (InMaintenance) return ServerStatus.Maintenance;
        if (LastHeartbeatAt is null) return ServerStatus.Pending;
        var silence = now - LastHeartbeatAt.Value;
        if (silence > thresholds.Critical) return ServerStatus.Offline;
        if (silence > thresholds.Warning) return ServerStatus.Unreachable;
        return ServerStatus.Online;
    }
}
