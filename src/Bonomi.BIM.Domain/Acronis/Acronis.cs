using System.Net;
using System.Net.Sockets;

namespace Bonomi.BIM.Domain.Acronis;

/// <summary>Estado de um plano de uma máquina, como o Acronis devolve (SDD §28.2).</summary>
public sealed record AcronisPolicyStatus(string Type, DateTimeOffset? LastRun, DateTimeOffset? LastSuccessRun, DateTimeOffset? NextRun)
{
    public bool IsBackup => Type.StartsWith("policy.backup", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Uma máquina no Acronis com o estado agregado da proteção.</summary>
public sealed record AcronisResourceStatus(string Id, string Name, string Status, string? PlanNames, IReadOnlyList<AcronisPolicyStatus> Policies);

/// <summary>Uma conta do Acronis Cyber Protect Cloud (D42, D43, D61). Somente leitura. A conta original tem o id <see cref="SingletonId"/>.</summary>
public sealed class AcronisIntegration
{
    public static readonly Guid SingletonId = Guid.Parse("00000000-0000-0000-0000-00000000ac01");

    private AcronisIntegration() { }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = DefaultName;
    public bool Enabled { get; private set; }
    public string DatacenterUrl { get; private set; } = "";
    public string ClientId { get; private set; } = "";
    public string? TenantId { get; private set; }
    public string? ProtectedSecret { get; private set; }
    public DateTimeOffset? LastSyncAt { get; private set; }
    public DateTimeOffset? LastAttemptAt { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public const string DefaultName = "Acronis";
    public const int MaxNameLength = 80;

    /// <summary>A conta original, usada pelas rotas antigas (D63).</summary>
    public static AcronisIntegration Create(string url, string clientId, string? tenantId, string? protectedSecret, bool enabled, DateTimeOffset now)
    {
        var i = new AcronisIntegration { Id = SingletonId };
        i.Update(url, clientId, tenantId, protectedSecret, enabled, now);
        return i;
    }

    /// <summary>Conta adicional, com id próprio (D61).</summary>
    public static AcronisIntegration CreateAccount(string name, string url, string clientId, string? tenantId, string? protectedSecret, bool enabled, DateTimeOffset now)
    {
        var i = new AcronisIntegration { Id = Guid.CreateVersion7(now) };
        i.Rename(name);
        i.Update(url, clientId, tenantId, protectedSecret, enabled, now);
        return i;
    }

    public void Rename(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new DomainException("Informe o nome da conta do Acronis.");
        if (name.Length > MaxNameLength) throw new DomainException($"O nome da conta tem no máximo {MaxNameLength} caracteres.");
        Name = name;
    }

    /// <summary>Segredo nulo mantém o atual (a tela nunca recebe o segredo de volta).</summary>
    public void Update(string url, string clientId, string? tenantId, string? protectedSecret, bool enabled, DateTimeOffset now)
    {
        url = (url ?? "").Trim().TrimEnd('/');
        if (!IsAllowedUrl(url))
            throw new DomainException("Informe a URL do datacenter do Acronis em HTTPS (ex.: https://br01-cloud.acronis.com).");
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Trim().Length > 200) throw new DomainException("Informe o client id do cliente de API.");
        tenantId = string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim();
        if (tenantId is not null && !Guid.TryParse(tenantId, out _)) throw new DomainException("O tenant do cliente é um identificador (GUID) do Acronis.");
        if ((protectedSecret ?? ProtectedSecret) is null) throw new DomainException("Informe o client secret do cliente de API.");
        DatacenterUrl = url; ClientId = clientId.Trim(); TenantId = tenantId; Enabled = enabled; UpdatedAt = now;
        if (protectedSecret is not null) ProtectedSecret = protectedSecret;
    }

    public void RecordSync(bool ok, string? error, DateTimeOffset now)
    {
        LastAttemptAt = now;
        if (ok) { LastSyncAt = now; LastError = null; }
        else LastError = error is { Length: > 500 } ? error[..500] : error;
    }

    /// <summary>HTTPS; HTTP só para localhost, IP privado ou nome sem ponto (D43, mesma regra do D40).</summary>
    public static bool IsAllowedUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (u.Scheme == Uri.UriSchemeHttps) return true;
        if (u.Scheme != Uri.UriSchemeHttp) return false;
        if (u.IsLoopback || !u.Host.Contains('.')) return true;
        if (!IPAddress.TryParse(u.Host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }
}

/// <summary>Máquina protegida pelo Acronis, atualizada a cada sincronização (D44).</summary>
public sealed class AcronisWorkload
{
    private AcronisWorkload() { }

    public Guid Id { get; private set; }
    /// <summary>Conta do Acronis de onde veio a máquina (D62).</summary>
    public Guid IntegrationId { get; private set; } = AcronisIntegration.SingletonId;
    public string ExternalId { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Status { get; private set; } = "";
    public string? Plans { get; private set; }
    public bool HasBackupPlan { get; private set; }
    public DateTimeOffset? LastBackupRun { get; private set; }
    public DateTimeOffset? LastBackupSuccess { get; private set; }
    public DateTimeOffset? NextBackupRun { get; private set; }
    public Guid? ServerId { get; private set; }
    public bool Removed { get; private set; }
    public DateTimeOffset FirstSeenAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static AcronisWorkload Create(AcronisResourceStatus s, Guid? serverId, DateTimeOffset now, Guid? integrationId = null)
    {
        var w = new AcronisWorkload { Id = Guid.CreateVersion7(now), ExternalId = s.Id, FirstSeenAt = now, IntegrationId = integrationId ?? AcronisIntegration.SingletonId };
        w.Update(s, serverId, now);
        return w;
    }

    public void Update(AcronisResourceStatus s, Guid? serverId, DateTimeOffset now)
    {
        var backups = s.Policies.Where(p => p.IsBackup).ToList();
        Name = s.Name.Length > 200 ? s.Name[..200] : s.Name;
        Status = (s.Status ?? "").Trim().ToLowerInvariant();
        Plans = s.PlanNames is { Length: > 500 } p ? p[..500] : s.PlanNames;
        HasBackupPlan = backups.Count > 0;
        LastBackupRun = backups.Max(b => b.LastRun);
        // Vários planos: vale o mais atrasado (um plano parado não pode ser escondido por outro em dia).
        LastBackupSuccess = backups.Count == 0 || backups.Any(b => b.LastSuccessRun is null) ? null : backups.Min(b => b.LastSuccessRun);
        NextBackupRun = backups.Where(b => b.NextRun is not null).Min(b => b.NextRun);
        ServerId = serverId; Removed = false; UpdatedAt = now;
    }

    public void MarkRemoved(DateTimeOffset now) { Removed = true; UpdatedAt = now; }

    /// <summary>Horas desde o último backup com sucesso (nunca: desde que o BIM viu a máquina); sem plano: nulo.</summary>
    public double? HoursSinceSuccess(DateTimeOffset now)
        => HasBackupPlan ? Math.Max(0, (now - (LastBackupSuccess ?? FirstSeenAt)).TotalHours) : null;

    /// <summary>0 ok, 1 aviso, 2 erro/crítico (D46). Estado desconhecido não alerta.</summary>
    public int StatusLevel => Status switch { "warning" => 1, "error" or "critical" => 2, _ => 0 };
}

/// <summary>Liga a máquina do Acronis ao servidor do BIM pelo nome curto (D45).</summary>
public static class AcronisMatcher
{
    public static Guid? Match(string acronisName, IEnumerable<(Guid Id, string Name, string Hostname)> servers)
    {
        var name = Short(acronisName);
        if (name.Length == 0) return null;
        foreach (var s in servers)
            if (Short(s.Name) == name || Short(s.Hostname) == name) return s.Id;
        return null;
    }

    private static string Short(string? n) => (n ?? "").Trim().Split('.')[0].ToUpperInvariant();
}
