namespace Bonomi.BIM.Contracts.Failover;

/// <summary>Endpoints do membro: SQL (quórum/roteamento) e, opcional, o receptor do agente (envio direto, SDD §23; nulo = mantém).</summary>
public sealed record MemberEndpointRequest(Guid ServerId, string SqlEndpoint, string? AgentEndpoint = null);

/// <summary>Testemunhas e endpoints SQL dos membros (SDD §16.2).</summary>
public sealed record FailoverSettingsRequest(IReadOnlyList<MemberEndpointRequest> Endpoints, IReadOnlyList<Guid> WitnessServerIds);

public sealed record QuorumVoterDto(Guid VoterId, string Name, string Kind, bool? PrimaryUnavailable, int ConsecutiveFailures, DateTimeOffset? ObservedAt);

public sealed record QuorumDto(Guid GroupId, bool Configured, bool Reached, int Votes, int Required, IReadOnlyList<QuorumVoterDto> Voters);

public sealed record ValidateFailoverRequest(Guid GroupId, Guid TargetServerId, bool Planned = false);

/// <summary>Resultado da validação antes do pedido (US004: estimativa de perda e motivos de bloqueio).</summary>
public sealed record FailoverValidationDto(
    bool Allowed, IReadOnlyList<string> Reasons, long Generation, DateTimeOffset? RecoveryPoint, DateTimeOffset? PrimaryLastBackupAt,
    int? PotentialLossSeconds, QuorumDto Quorum);

public sealed record CreateFailoverRequest(
    Guid GroupId, Guid TargetServerId, bool Planned, string? FencingMethod, string? FencingEvidence, string? FormerPrimaryShippingPath);

public sealed record CreateFailbackRequest(Guid GroupId, Guid ServerId, string ShippingPath);

public sealed record FailoverStepDto(string Type, string Status, int Attempts, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, string? Detail, string? Error);

public sealed record FailoverDto(
    Guid Id, string Kind, Guid GroupId, string GroupName, Guid TargetServerId, string TargetServerName, string Status, long BaseGeneration,
    string RequestedBy, DateTimeOffset RequestedAt, string? FencingMethod, string? FencingEvidence, string? ShippingPath,
    string? ApprovedBy, DateTimeOffset? ApprovedAt, DateTimeOffset? ApprovalExpiresAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
    DateTimeOffset? RecoveryPoint, int? ObservedRpoSeconds, int? ObservedRtoSeconds, string? NextStep, IReadOnlyList<FailoverStepDto> Steps,
    bool IsAutomatic = false, bool SelfApproved = false, Guid? RequestedById = null);

/// <summary>Aprovação. O código MFA só é usado quando quem aprova é quem pediu (modo operador único, SDD §39).</summary>
public sealed record ApproveFailoverRequest(string? MfaCode = null);

/// <summary>Liga (com código MFA) ou desliga o modo operador único do grupo (SDD §39).</summary>
public sealed record SingleOperatorRequest(bool Enabled, string? MfaCode = null);

/// <summary>Liga/desliga e ajusta o failover automático de um grupo (SDD §22.2).</summary>
public sealed record AutomaticFailoverRequest(bool Enabled, int DetectionSeconds = 90, int MaxDataLossSeconds = 300, int CooldownMinutes = 60,
    Guid? PreferredTargetServerId = null);

/// <summary>Política e estado ao vivo do automático (SDD §22.3).</summary>
public sealed record AutomaticFailoverDto(
    Guid GroupId, bool Enabled, int DetectionSeconds, int MaxDataLossSeconds, int CooldownMinutes, Guid? PreferredTargetServerId,
    string? EnabledBy, DateTimeOffset? EnabledAt, string State, IReadOnlyList<string> Reasons, int? SecondsRemaining,
    DateTimeOffset? SuspectedSince, string? TargetServerName, bool PrimarySelfFenced);

// ---- Comandos de agente (payload e resultado em JSON) ----

/// <summary>FenceServer na troca planejada: tail-log NORECOVERY de cada banco e envio para Destination.</summary>
/// <summary>Troca planejada: tail-log e envio ao alvo pela pasta (<see cref="Destination"/>) ou direto ao agente (<see cref="Target"/>, SDD §23).</summary>
public sealed record FenceCommandPayload(IReadOnlyList<string> Databases, string Destination,
    Bonomi.BIM.Contracts.Sync.ShippingTarget? Target = null, Guid GroupId = default, long Generation = 0);

/// <summary>RestoreLog: aplicar tudo o que está na pasta de entrada, ignorando pausa. RequiredLsns: mínimo exigido (troca planejada).</summary>
public sealed record ApplyLogsPayload(IReadOnlyList<string> Databases, IReadOnlyDictionary<string, string>? RequiredLsns);

public sealed record ReplicaPoint(string? Lsn, DateTimeOffset? RecoveryPoint);

/// <summary>PromoteReplica, ValidatePrimary e RebuildReplica.</summary>
public sealed record DatabasesPayload(IReadOnlyList<string> Databases);

/// <summary>Ensaio guiado de failover (RF113, SDD §26): não muda nada.</summary>
public sealed record RehearsalRequest(Guid GroupId, Guid TargetServerId, bool Planned = true);

public sealed record RehearsalStepDto(string Type, string Status, string Title, string Explanation);

public sealed record RehearsalDto(
    Guid Id, Guid GroupId, string GroupName, Guid TargetServerId, string TargetServerName, bool Planned, bool Ready,
    IReadOnlyList<RehearsalStepDto> Steps, int EstimatedRtoSeconds, string RtoBasis, int? EstimatedLossSeconds, IReadOnlyList<string> Blockers,
    QuorumDto Quorum, string RequestedBy, DateTimeOffset At);
