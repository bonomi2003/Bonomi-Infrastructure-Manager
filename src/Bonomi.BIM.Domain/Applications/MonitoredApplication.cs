namespace Bonomi.BIM.Domain.Applications;

/// <summary>Tipos de endpoint padronizados (seção 9 da especificação).</summary>
public enum EndpointKind { Live, Ready, Startup, Dependencies }

public enum EndpointHealth { Unknown, Healthy, Degraded, Down, Maintenance }

/// <summary>Dados para configurar um endpoint de health check (RF116).</summary>
public sealed record HealthEndpointSpec(
    EndpointKind Kind, string Url, int ExpectedStatus, int TimeoutMs, int SlowMs, int IntervalSeconds, string? AuthHeader);

public sealed class HealthEndpoint
{
    private HealthEndpoint() { }

    internal HealthEndpoint(Guid id, HealthEndpointSpec s)
    {
        Id = id;
        Apply(s);
    }

    public Guid Id { get; private set; }
    public EndpointKind Kind { get; private set; }
    public string Url { get; private set; } = "";
    public int ExpectedStatus { get; private set; }
    public int TimeoutMs { get; private set; }
    public int SlowMs { get; private set; }
    public int IntervalSeconds { get; private set; }
    /// <summary>Cabeçalho de autenticação (ex.: "Authorization: Bearer x"), para /health/dependencies.</summary>
    public string? AuthHeader { get; private set; }

    internal void Apply(HealthEndpointSpec s)
    {
        if (!Uri.TryCreate(s.Url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new DomainException($"URL de health check inválida: {s.Url}. Use http:// ou https://.");
        if (s.ExpectedStatus is < 100 or > 599) throw new DomainException("Status HTTP esperado inválido.");
        if (s.TimeoutMs is < 500 or > 60_000) throw new DomainException("Timeout deve ficar entre 500 ms e 60 s.");
        if (s.SlowMs < 1) throw new DomainException("Limite de lentidão deve ser positivo.");
        if (s.IntervalSeconds is < 5 or > 3600) throw new DomainException("Intervalo deve ficar entre 5 s e 1 h.");
        Kind = s.Kind; Url = uri.ToString(); ExpectedStatus = s.ExpectedStatus; TimeoutMs = s.TimeoutMs;
        SlowMs = s.SlowMs; IntervalSeconds = s.IntervalSeconds; AuthHeader = string.IsNullOrWhiteSpace(s.AuthHeader) ? null : s.AuthHeader.Trim();
    }

    public HealthEndpointSettings Settings => new(SlowMs);
}

/// <summary>Janela de manutenção programada (RF123): health checks continuam, alertas não.</summary>
public sealed class MaintenanceWindow
{
    private MaintenanceWindow() { }

    public MaintenanceWindow(Guid id, DateTimeOffset startsAt, DateTimeOffset endsAt, string reason, string createdBy)
    {
        Id = id; StartsAt = startsAt; EndsAt = endsAt; Reason = reason; CreatedBy = createdBy;
    }

    public Guid Id { get; private set; }
    public DateTimeOffset StartsAt { get; private set; }
    public DateTimeOffset EndsAt { get; private set; }
    public string Reason { get; private set; } = "";
    public string CreatedBy { get; private set; } = "";

    public bool Covers(DateTimeOffset at) => at >= StartsAt && at < EndsAt;

    internal void EndAt(DateTimeOffset now) => EndsAt = StartsAt > now ? StartsAt : now;
}

/// <summary>Aplicação ou serviço monitorado (RF115).</summary>
public sealed class MonitoredApplication
{
    private readonly List<HealthEndpoint> _endpoints = new();
    private readonly List<MaintenanceWindow> _maintenance = new();

    private MonitoredApplication() { }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = "";
    public Guid EnvironmentId { get; private set; }
    public string? Description { get; private set; }
    /// <summary>Grupo de sincronização do banco da aplicação: o failover valida o readiness dela (SDD §17.1).</summary>
    public Guid? SyncGroupId { get; private set; }
    /// <summary>Dependências declaradas (RF120), só informativas.</summary>
    public List<string> Dependencies { get; private set; } = new();
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public IReadOnlyList<HealthEndpoint> Endpoints => _endpoints;
    public IReadOnlyList<MaintenanceWindow> Maintenance => _maintenance;

    public static MonitoredApplication Create(string name, Guid environmentId, string? description, Guid? syncGroupId, IEnumerable<string> dependencies, DateTimeOffset now)
    {
        var app = new MonitoredApplication { Id = Guid.CreateVersion7(now), CreatedAt = now };
        app.Update(name, environmentId, description, syncGroupId, dependencies, now);
        return app;
    }

    public void Update(string name, Guid environmentId, string? description, Guid? syncGroupId, IEnumerable<string> dependencies, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120) throw new DomainException("Nome da aplicação é obrigatório (até 120 caracteres).");
        Name = name.Trim(); EnvironmentId = environmentId; Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        SyncGroupId = syncGroupId;
        Dependencies = dependencies.Select(d => d.Trim()).Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        UpdatedAt = now;
    }

    /// <summary>Substitui os endpoints; mantém o id dos que continuam com o mesmo tipo e URL (o histórico segue ligado).</summary>
    public void SetEndpoints(IReadOnlyList<HealthEndpointSpec> specs, DateTimeOffset now)
    {
        var next = new List<HealthEndpoint>();
        foreach (var s in specs)
        {
            var existing = _endpoints.FirstOrDefault(e => e.Kind == s.Kind && string.Equals(e.Url, new Uri(Valid(s.Url)).ToString(), StringComparison.Ordinal));
            if (existing is not null) { existing.Apply(s); next.Add(existing); }
            else next.Add(new HealthEndpoint(Guid.CreateVersion7(now), s));
        }
        if (next.GroupBy(e => (e.Kind, e.Url)).Any(g => g.Count() > 1)) throw new DomainException("Endpoint repetido.");
        _endpoints.Clear();
        _endpoints.AddRange(next);
        UpdatedAt = now;
    }

    private static string Valid(string url) => Uri.TryCreate(url, UriKind.Absolute, out _) ? url
        : throw new DomainException($"URL de health check inválida: {url}. Use http:// ou https://.");

    public MaintenanceWindow ScheduleMaintenance(DateTimeOffset startsAt, DateTimeOffset endsAt, string reason, string by, DateTimeOffset now)
    {
        if (endsAt <= startsAt) throw new DomainException("O fim da manutenção deve ser depois do início.");
        if (endsAt <= now) throw new DomainException("A manutenção já terminou.");
        if (endsAt - startsAt > TimeSpan.FromDays(7)) throw new DomainException("Manutenção de no máximo 7 dias.");
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("Informe o motivo da manutenção.");
        var w = new MaintenanceWindow(Guid.CreateVersion7(now), startsAt, endsAt, reason.Trim(), by);
        _maintenance.RemoveAll(m => m.EndsAt < now - TimeSpan.FromDays(30));
        _maintenance.Add(w);
        UpdatedAt = now;
        return w;
    }

    public void EndMaintenance(Guid windowId, DateTimeOffset now)
    {
        var w = _maintenance.FirstOrDefault(m => m.Id == windowId) ?? throw new DomainException("Janela de manutenção não encontrada.");
        w.EndAt(now);
        UpdatedAt = now;
    }

    public bool InMaintenance(DateTimeOffset at) => _maintenance.Any(m => m.Covers(at));
}
