namespace Bonomi.BIM.Contracts.Acronis;

/// <summary>Configuração da integração com o Acronis Cyber Protect Cloud (SDD §28). O segredo nunca volta.</summary>
public sealed record AcronisIntegrationDto(bool Configured, bool Enabled, string? DatacenterUrl, string? ClientId, string? TenantId,
    bool SecretConfigured, DateTimeOffset? LastSyncAt, DateTimeOffset? LastAttemptAt, string? LastError, int Machines, int SyncMinutes);

/// <summary>ClientSecret nulo mantém o atual.</summary>
public sealed record SaveAcronisIntegrationRequest(bool Enabled, string DatacenterUrl, string ClientId, string? TenantId, string? ClientSecret);

public sealed record AcronisSyncResult(bool Ok, int Machines, int Added, int Removed, string? Error);

public sealed record AcronisWorkloadDto(Guid Id, string ExternalId, string Name, string Status, int StatusLevel, string? Plans, bool HasBackupPlan,
    DateTimeOffset? LastBackupRun, DateTimeOffset? LastBackupSuccess, DateTimeOffset? NextBackupRun, double? HoursSinceSuccess,
    Guid? ServerId, string? ServerName, bool Removed, DateTimeOffset UpdatedAt, Guid IntegrationId = default, string? IntegrationName = null);

/// <summary>Uma conta do Acronis (SDD §32, D61). O segredo nunca volta.</summary>
public sealed record AcronisAccountDto(Guid Id, string Name, bool Enabled, string DatacenterUrl, string ClientId, string? TenantId,
    bool SecretConfigured, DateTimeOffset? LastSyncAt, DateTimeOffset? LastAttemptAt, string? LastError, int Machines, int SyncMinutes);

/// <summary>ClientSecret nulo mantém o atual (obrigatório ao criar).</summary>
public sealed record SaveAcronisAccountRequest(string Name, bool Enabled, string DatacenterUrl, string ClientId, string? TenantId, string? ClientSecret);
