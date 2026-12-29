namespace Bonomi.BIM.Contracts.Sync;

/// <summary>Secundário do grupo: pasta compartilhada, ou envio direto ao agente em <paramref name="AgentEndpoint"/> (SDD §23).</summary>
public sealed record SyncSecondaryRequest(Guid ServerId, string ShippingPath, string? AgentEndpoint = null);

/// <summary>Nova pasta de entrega de um secundário (SDD §21.4).</summary>
public sealed record ChangeShippingPathRequest(string ShippingPath, string? AgentEndpoint = null);

/// <summary>Pasta a testar pelo agente do servidor (SDD §21.5).</summary>
public sealed record ShippingPathTestRequest(string Path);

public sealed record CreateSyncGroupRequest(
    string Name, Guid PrimaryServerId, IReadOnlyList<string> Databases, IReadOnlyList<SyncSecondaryRequest> Secondaries,
    int SynchronizationIntervalSeconds = 30, int WarningLagSeconds = 120, int CriticalLagSeconds = 600);

/// <summary>Uma réplica = um banco em um secundário. LSN como texto (25 dígitos).</summary>
public sealed record ReplicaDto(
    Guid MemberId, Guid ServerId, string ServerName, string ShippingPath, string DatabaseName, string State, string? SqlState,
    int? LagSeconds, DateTimeOffset? RecoveryPoint, int PendingFiles, string? RestoredLsn, string? BlockReason, string? LastError,
    DateTimeOffset? ReportedAt);

public sealed record SyncGroupDto(
    Guid Id, string Name, Guid PrimaryServerId, string PrimaryServerName, IReadOnlyList<string> Databases, string State, bool IsPaused,
    int SynchronizationIntervalSeconds, int WarningLagSeconds, int CriticalLagSeconds, int? MaxLagSeconds, DateTimeOffset? LastSuccessfulRestoreAt,
    IReadOnlyList<ReplicaDto> Replicas, DateTimeOffset CreatedAt, long Generation = 1, string? WriteEndpoint = null,
    IReadOnlyList<SyncMemberDto>? Members = null, IReadOnlyList<SyncWitnessDto>? Witnesses = null,
    string? SingleOperatorEnabledBy = null, DateTimeOffset? SingleOperatorEnabledAt = null);

/// <summary>Membro do grupo com papel atual (Primary, Secondary, Fenced) e endpoint SQL (SDD §16).</summary>
public sealed record SyncMemberDto(Guid MemberId, Guid ServerId, string ServerName, string Role, string? SqlEndpoint, string? ShippingPath,
    string? AgentEndpoint = null);

public sealed record SyncWitnessDto(Guid ServerId, string ServerName);

public sealed record SyncOperationDto(
    Guid Id, Guid MemberId, string ServerName, string DatabaseName, string Type, string FileName, string? FirstLsn, string? LastLsn,
    bool Succeeded, string? Message, DateTimeOffset OccurredAt);

// ---- Canal do agente (gRPC) ----

/// <summary>O que o agente deve fazer em um grupo (SDD §15.4). Primário: envia para Destinations. Secundário: restaura.</summary>
public sealed record SyncAssignment(
    Guid GroupId, string GroupName, string Role, IReadOnlyList<string> Databases, IReadOnlyList<string> Destinations, bool IsPaused,
    int SynchronizationIntervalSeconds, long Generation = 1, string? PrimaryEndpoint = null,
    bool Automatic = false, bool FenceRequested = false, IReadOnlyList<string>? PeerEndpoints = null,
    IReadOnlyList<ShippingTarget>? Targets = null, IReadOnlyList<PeerSender>? AllowedSenders = null);

/// <summary>Destino de envio do primário (SDD §23): com <see cref="AgentEndpoint"/>, direto ao agente por mTLS; sem, pela pasta.</summary>
public sealed record ShippingTarget(Guid ServerId, string? ShippingPath, string? AgentEndpoint, Guid? PeerAgentId, string? PeerThumbprint);

/// <summary>Agente que o receptor do secundário aceita (o primário da geração atual), identificado pelo certificado vigente.</summary>
public sealed record PeerSender(Guid AgentId, string Thumbprint);

public sealed record ReplicaStatusReport(
    string DatabaseName, string SqlState, decimal? RestoredLsn, DateTimeOffset? LastRestoredBackupFinishedAt, int PendingFiles,
    string? BlockReason, string? LastError);

public sealed record SyncOperationReport(
    string DatabaseName, string Type, string FileName, Guid? BackupSetUuid, decimal? FirstLsn, decimal? LastLsn, bool Succeeded,
    string? Message, DateTimeOffset OccurredAt);

/// <summary>Sonda do primário feita por secundário ou testemunha (RF100: só "indisponível" após falhas seguidas).</summary>
public sealed record PrimaryProbeReport(bool PrimaryUnavailable, int ConsecutiveFailures, DateTimeOffset ObservedAt);

public sealed record SyncStatusReport(Guid GroupId, IReadOnlyList<ReplicaStatusReport> Replicas, IReadOnlyList<SyncOperationReport> Operations,
    bool? SqlReachable = null, PrimaryProbeReport? Probe = null, bool? SelfFenced = null);

// ---- Endereço SQL fixo (SDD §41) ----

/// <summary>O agente escuta em 127.0.0.1:<see cref="Port"/> e encaminha para <see cref="Endpoint"/>, o primário da geração.</summary>
/// <param name="Candidates">Endpoints SQL de todos os membros: o agente testa se alcança cada um (D90).</param>
public sealed record SqlRoute(Guid GroupId, int Port, string? Endpoint, long Generation, IReadOnlyList<string> Candidates);

/// <summary>Estado de uma rota no agente. <see cref="Unreachable"/>: candidatos sem conexão TCP a partir deste servidor.</summary>
public sealed record SqlRouteStatus(Guid GroupId, int Port, long Generation, string? Endpoint, bool Listening, string? Error,
    int ActiveConnections, IReadOnlyList<string> Unreachable);

/// <summary>Porta fixa e servidores de aplicação do grupo; lista vazia desliga (D91).</summary>
public sealed record SqlRoutingRequest(int Port, IReadOnlyList<Guid> ServerIds);

/// <summary>State: Ready, Waiting (rota nova ainda não confirmada), Failed (porta não abriu) ou Offline (sem notícia recente).</summary>
public sealed record SqlRouteServerDto(Guid ServerId, string ServerName, string State, string? Endpoint, string? Error, int ActiveConnections,
    IReadOnlyList<string> Unreachable, DateTimeOffset? ReportedAt);

public sealed record SqlRoutingDto(int Port, IReadOnlyList<SqlRouteServerDto> Servers);
