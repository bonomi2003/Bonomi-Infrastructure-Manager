namespace Bonomi.BIM.Contracts.Monitoring;

// ---- Aplicações e health checks (SDD §17.1) ----

public sealed record HealthEndpointRequest(string Kind, string Url, int ExpectedStatus = 200, int TimeoutMs = 5000, int SlowMs = 1000,
    int IntervalSeconds = 15, string? AuthHeader = null);

public sealed record SaveApplicationRequest(string Name, Guid EnvironmentId, string? Description, Guid? SyncGroupId,
    IReadOnlyList<string>? Dependencies, IReadOnlyList<HealthEndpointRequest> Endpoints);

public sealed record HealthEndpointDto(Guid Id, string Kind, string Url, int ExpectedStatus, int TimeoutMs, int SlowMs, int IntervalSeconds,
    bool HasAuthHeader, string Health, int ConsecutiveFailures, int? LastDurationMs, string? LastError, DateTimeOffset? LastCheckAt,
    DateTimeOffset? CertificateExpiresAt);

public sealed record MaintenanceDto(Guid Id, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Reason, string CreatedBy);

public sealed record ApplicationDto(Guid Id, string Name, Guid EnvironmentId, string? Description, Guid? SyncGroupId,
    IReadOnlyList<string> Dependencies, string Health, double? Availability24h, IReadOnlyList<HealthEndpointDto> Endpoints,
    IReadOnlyList<MaintenanceDto> Maintenance, DateTimeOffset CreatedAt);

public sealed record HealthCheckDto(Guid EndpointId, DateTimeOffset At, bool Up, int? StatusCode, int DurationMs, string? Error);

public sealed record OutageDto(Guid EndpointId, string Kind, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, int DurationSeconds, string? LastError);

public sealed record AvailabilityDto(int Days, double? Percent, int ObservedSeconds, int DownSeconds);

public sealed record ScheduleMaintenanceRequest(DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Reason);

// ---- Alertas (SDD §17.2) ----

public sealed record AlertRuleDto(string Key, string Name, double Warning, double Critical, int ConsecutiveSamples, bool LowerIsWorse, bool Enabled);

public sealed record UpdateAlertRuleRequest(double Warning, double Critical, int ConsecutiveSamples, bool Enabled);

public sealed record AlertStateDto(string RuleKey, string Resource, string RootResource, string RootName, string Level, string Message,
    DateTimeOffset Since, DateTimeOffset UpdatedAt);

// ---- Incidentes (SDD §17.3) ----

public sealed record IncidentAlertDto(string RuleKey, string Resource, string Level, string PeakLevel, string Message, DateTimeOffset RaisedAt, DateTimeOffset UpdatedAt);

public sealed record IncidentEventDto(DateTimeOffset At, string Kind, string Actor, string Text);

public sealed record IncidentDto(Guid Id, long Number, string Title, string RootResource, string RootName, string Status, string Severity,
    string? Assignee, string? RootCause, bool AutoResolved, DateTimeOffset OpenedAt, DateTimeOffset? AcknowledgedAt, DateTimeOffset? ResolvedAt,
    IReadOnlyList<IncidentAlertDto> Alerts, IReadOnlyList<IncidentEventDto> Timeline);

public sealed record IncidentMetricsDto(int Days, int Total, int Open, int? MeanTimeToAcknowledgeSeconds, int? MeanTimeToResolveSeconds);

public sealed record AssignIncidentRequest(string Assignee);

public sealed record IncidentNoteRequest(string Text);

public sealed record ResolveIncidentRequest(string RootCause);

// ---- Notificações (SDD §17.4) ----

/// <summary>Settings sem segredo; Secret só na escrita (senha SMTP, token do bot ou segredo do webhook) e nunca devolvido.</summary>
public sealed record NotificationChannelDto(string Kind, bool Enabled, IReadOnlyDictionary<string, string> Settings, bool SecretConfigured,
    DateTimeOffset? LastSentAt, string? LastError);

public sealed record SaveNotificationChannelRequest(bool Enabled, IReadOnlyDictionary<string, string> Settings, string? Secret);

public sealed record NotificationDeliveryDto(Guid Id, string Channel, string Event, string Subject, string Status, int Attempts,
    DateTimeOffset CreatedAt, DateTimeOffset? SentAt, string? LastError);

// ---- Auditoria (SDD §17.5) ----

public sealed record AuditQuery(string? Actor, string? Action, string? Target, DateTimeOffset? From, DateTimeOffset? To, long? Before, int Take = 100);
public sealed record ChannelTestResult(bool Ok, string? Error);

/// <summary>Configuração em uso dos health checks (SDD §26, D35).</summary>
public sealed record ApplicationSettingsDto(int HealthCheckRetentionDays);
