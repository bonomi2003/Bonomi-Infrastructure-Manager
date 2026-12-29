using Bonomi.BIM.Contracts.Grpc;
using Google.Protobuf.WellKnownTypes;

namespace Bonomi.BIM.Contracts.Agents;

/// <summary>Conversão entre os DTOs de agente e as mensagens gRPC (mesmo contrato nos dois transportes).</summary>
public static class GrpcMapping
{
    public static HeartbeatMessage ToMessage(this HeartbeatRequest r)
    {
        var m = new HeartbeatMessage();
        if (r.OperatingSystem is not null) m.OperatingSystem = r.OperatingSystem;
        if (r.CpuCount is { } cpu) m.CpuCount = cpu;
        if (r.MemoryBytes is { } mem) m.MemoryBytes = mem;
        if (r.StorageBytes is { } sto) m.StorageBytes = sto;
        if (r.AgentVersion is not null) m.AgentVersion = r.AgentVersion;
        if (r.Metrics is { } x)
            m.Metrics = new MetricsMessage
            {
                CpuPercent = x.CpuPercent, MemoryPercent = x.MemoryPercent, DiskPercent = x.DiskPercent,
                NetworkInBytesPerSec = x.NetworkInBytesPerSec, NetworkOutBytesPerSec = x.NetworkOutBytesPerSec,
                CollectedAt = x.CollectedAt is { } at ? Timestamp.FromDateTimeOffset(at) : null
            };
        return m;
    }

    public static HeartbeatRequest ToRequest(this HeartbeatMessage m) => new(
        m.HasOperatingSystem ? m.OperatingSystem : null,
        m.HasCpuCount ? m.CpuCount : null,
        m.HasMemoryBytes ? m.MemoryBytes : null,
        m.HasStorageBytes ? m.StorageBytes : null,
        m.HasAgentVersion ? m.AgentVersion : null,
        m.Metrics is { } x
            ? new MetricsPayload(x.CpuPercent, x.MemoryPercent, x.DiskPercent, x.NetworkInBytesPerSec, x.NetworkOutBytesPerSec,
                x.CollectedAt?.ToDateTimeOffset())
            : null);

    public static ContainerInfo ToMessage(this ContainerReport r)
    {
        var m = new ContainerInfo
        {
            ContainerId = r.ContainerId, Name = r.Name ?? "", Image = r.Image ?? "", State = r.State ?? "", Status = r.Status ?? "",
            StartedAt = r.StartedAt is { } at ? Timestamp.FromDateTimeOffset(at) : null
        };
        if (r.CpuPercent is { } cpu) m.CpuPercent = cpu;
        if (r.MemoryBytes is { } mem) m.MemoryBytes = mem;
        if (r.Details is { } d)
        {
            m.HasDetails = true;
            if (d.RestartCount is { } rc) m.RestartCount = rc;
            m.RestartPolicy = d.RestartPolicy ?? "";
            m.ComposeProject = d.ComposeProject ?? "";
            m.ComposeService = d.ComposeService ?? "";
            m.Ports = d.Ports ?? "";
            m.Networks = d.Networks ?? "";
            m.Mounts = d.Mounts ?? "";
            if (d.CpuLimit is { } cl) m.CpuLimit = cl;
            if (d.MemoryLimitBytes is { } ml) m.MemoryLimitBytes = ml;
        }
        return m;
    }

    public static ContainerReport ToReport(this ContainerInfo m) => new(
        m.ContainerId, m.Name, m.Image, m.State, m.Status, m.StartedAt?.ToDateTimeOffset(),
        m.HasCpuPercent ? m.CpuPercent : null, m.HasMemoryBytes ? m.MemoryBytes : null,
        m.HasDetails ? new ContainerReportDetails(m.HasRestartCount ? m.RestartCount : null, Empty(m.RestartPolicy), Empty(m.ComposeProject),
            Empty(m.ComposeService), Empty(m.Ports), Empty(m.Networks), Empty(m.Mounts), m.HasCpuLimit ? m.CpuLimit : null,
            m.HasMemoryLimitBytes ? m.MemoryLimitBytes : null) : null);

    public static AgentCommandMessage ToMessage(this AgentCommandEnvelope e) => new()
    {
        Id = e.Id.ToString(), Type = e.Type, Payload = e.Payload, IdempotencyKey = e.IdempotencyKey,
        ExpiresAt = Timestamp.FromDateTimeOffset(e.ExpiresAt)
    };

    public static AgentCommandEnvelope ToEnvelope(this AgentCommandMessage m)
        => new(Guid.Parse(m.Id), m.Type, m.Payload, m.IdempotencyKey, m.ExpiresAt.ToDateTimeOffset());

    public static CommandResult ToMessage(this AgentCommandResult r) => new()
    {
        CommandId = r.CommandId.ToString(), Succeeded = r.Succeeded, Result = r.Result ?? "", Error = r.Error ?? ""
    };

    public static AgentCommandResult ToResult(this CommandResult m)
        => new(Guid.TryParse(m.CommandId, out var id) ? id : Guid.Empty, m.Succeeded,
            string.IsNullOrEmpty(m.Result) ? null : m.Result, string.IsNullOrEmpty(m.Error) ? null : m.Error);

    public static DatabaseInfo ToMessage(this DatabaseReport r)
    {
        var m = new DatabaseInfo
        {
            InstanceName = r.InstanceName, Version = r.Version, Edition = r.Edition, EngineEdition = r.EngineEdition, Name = r.Name,
            State = r.State, RecoveryModel = r.RecoveryModel, DataSizeBytes = r.DataSizeBytes, LogSizeBytes = r.LogSizeBytes,
            ActiveConnections = r.ActiveConnections
        };
        if (r.LogUsedBytes is { } used) m.LogUsedBytes = used;
        if (r.AutoClose is { } ac) m.AutoClose = ac;
        if (r.AutoShrink is { } ash) m.AutoShrink = ash;
        m.PageVerify = r.PageVerify ?? "";
        if (r.BlockedSessions is { } bs) m.BlockedSessions = bs;
        if (r.LongestBlockSeconds is { } lb) m.LongestBlockSeconds = lb;
        return m;
    }

    public static DatabaseReport ToReport(this DatabaseInfo m) => new(
        m.InstanceName, m.Version, m.Edition, m.EngineEdition, m.Name, m.State, m.RecoveryModel, m.DataSizeBytes, m.LogSizeBytes,
        m.HasLogUsedBytes ? m.LogUsedBytes : null, m.ActiveConnections,
        m.HasAutoClose ? m.AutoClose : null, m.HasAutoShrink ? m.AutoShrink : null, Empty(m.PageVerify),
        m.HasBlockedSessions ? m.BlockedSessions : null, m.HasLongestBlockSeconds ? m.LongestBlockSeconds : null);

    public static BackupMessage ToMessage(this BackupReport r) => new()
    {
        InstanceName = r.InstanceName, DatabaseName = r.DatabaseName, BackupType = r.BackupType, Succeeded = r.Succeeded, Error = r.Error ?? "",
        FileName = r.FileName ?? "", FilePath = r.FilePath ?? "", SizeBytes = r.SizeBytes, Sha256 = r.Sha256 ?? "",
        FirstLsn = Lsn(r.FirstLsn), LastLsn = Lsn(r.LastLsn), CheckpointLsn = Lsn(r.CheckpointLsn), DatabaseBackupLsn = Lsn(r.DatabaseBackupLsn),
        RecoveryForkId = r.RecoveryForkId?.ToString() ?? "", FirstRecoveryForkId = r.FirstRecoveryForkId?.ToString() ?? "",
        BackupSetUuid = r.BackupSetUuid?.ToString() ?? "", StartedAt = Timestamp.FromDateTimeOffset(r.StartedAt),
        FinishedAt = Timestamp.FromDateTimeOffset(r.FinishedAt), CommandId = r.CommandId?.ToString() ?? "", TransferError = r.TransferError ?? ""
    };

    public static BackupReport ToReport(this BackupMessage m) => new(
        m.InstanceName, m.DatabaseName, m.BackupType, m.Succeeded, Empty(m.Error), Empty(m.FileName), Empty(m.FilePath), m.SizeBytes, Empty(m.Sha256),
        ParseLsn(m.FirstLsn), ParseLsn(m.LastLsn), ParseLsn(m.CheckpointLsn), ParseLsn(m.DatabaseBackupLsn),
        ParseGuid(m.RecoveryForkId), ParseGuid(m.FirstRecoveryForkId), ParseGuid(m.BackupSetUuid),
        m.StartedAt?.ToDateTimeOffset() ?? default, m.FinishedAt?.ToDateTimeOffset() ?? default, ParseGuid(m.CommandId), Empty(m.TransferError));

    public static SyncAssignmentMessage ToMessage(this Sync.SyncAssignment a)
    {
        var m = new SyncAssignmentMessage { GroupId = a.GroupId.ToString(), GroupName = a.GroupName, Role = a.Role, IsPaused = a.IsPaused,
            SynchronizationIntervalSeconds = a.SynchronizationIntervalSeconds, Generation = a.Generation, PrimaryEndpoint = a.PrimaryEndpoint ?? "",
            Automatic = a.Automatic, FenceRequested = a.FenceRequested };
        m.PeerEndpoints.AddRange(a.PeerEndpoints ?? []);
        m.Databases.AddRange(a.Databases);
        m.Destinations.AddRange(a.Destinations);
        m.Targets.AddRange((a.Targets ?? []).Select(t => new ShippingTargetMessage
        {
            ServerId = t.ServerId.ToString(), ShippingPath = t.ShippingPath ?? "", AgentEndpoint = t.AgentEndpoint ?? "",
            PeerAgentId = t.PeerAgentId?.ToString() ?? "", PeerThumbprint = t.PeerThumbprint ?? ""
        }));
        m.AllowedSenders.AddRange((a.AllowedSenders ?? []).Select(p => new PeerSenderMessage { AgentId = p.AgentId.ToString(), Thumbprint = p.Thumbprint }));
        return m;
    }

    public static Sync.SyncAssignment ToAssignment(this SyncAssignmentMessage m) => new(
        ParseGuid(m.GroupId) ?? Guid.Empty, m.GroupName, m.Role, m.Databases.ToList(), m.Destinations.ToList(), m.IsPaused, m.SynchronizationIntervalSeconds,
        m.Generation, Empty(m.PrimaryEndpoint), m.Automatic, m.FenceRequested, m.PeerEndpoints.ToList(),
        m.Targets.Select(t => new Sync.ShippingTarget(ParseGuid(t.ServerId) ?? Guid.Empty, Empty(t.ShippingPath), Empty(t.AgentEndpoint),
            ParseGuid(t.PeerAgentId), Empty(t.PeerThumbprint))).ToList(),
        m.AllowedSenders.Where(p => ParseGuid(p.AgentId) is not null).Select(p => new Sync.PeerSender(ParseGuid(p.AgentId)!.Value, p.Thumbprint)).ToList());

    public static SqlRouteMessage ToMessage(this Sync.SqlRoute r)
    {
        var m = new SqlRouteMessage { GroupId = r.GroupId.ToString(), Port = r.Port, Endpoint = r.Endpoint ?? "", Generation = r.Generation };
        m.Candidates.AddRange(r.Candidates);
        return m;
    }

    public static Sync.SqlRoute ToRoute(this SqlRouteMessage m)
        => new(ParseGuid(m.GroupId) ?? Guid.Empty, m.Port, Empty(m.Endpoint), m.Generation, m.Candidates.ToList());

    public static SqlRouteStatusMessage ToMessage(this Sync.SqlRouteStatus s)
    {
        var m = new SqlRouteStatusMessage { GroupId = s.GroupId.ToString(), Port = s.Port, Generation = s.Generation, Endpoint = s.Endpoint ?? "",
            Listening = s.Listening, Error = s.Error ?? "", ActiveConnections = s.ActiveConnections };
        m.Unreachable.AddRange(s.Unreachable);
        return m;
    }

    public static Sync.SqlRouteStatus ToStatus(this SqlRouteStatusMessage m) => new(ParseGuid(m.GroupId) ?? Guid.Empty, m.Port, m.Generation,
        Empty(m.Endpoint), m.Listening, Empty(m.Error), m.ActiveConnections, m.Unreachable.ToList());

    public static BackupPolicyMessage ToMessage(this Databases.AgentBackupPolicy p) => new()
    {
        InstanceName = p.InstanceName, DatabaseName = p.DatabaseName, FullAtUtc = p.FullAtUtc, FullEnabled = p.FullEnabled,
        LogIntervalSeconds = p.LogIntervalSeconds, DifferentialIntervalHours = p.DifferentialIntervalHours, MonthlyDay = p.MonthlyDay,
        MonthlyAtUtc = p.MonthlyAtUtc, FullRetentionDays = p.FullRetentionDays, DifferentialRetentionDays = p.DifferentialRetentionDays,
        LogRetentionDays = p.LogRetentionDays, MonthlyRetentionMonths = p.MonthlyRetentionMonths, RetentionEnabled = p.RetentionEnabled, AutomaticEnabled = p.AutomaticEnabled
    };

    public static Databases.AgentBackupPolicy ToPolicy(this BackupPolicyMessage m) => new(
        m.InstanceName, m.DatabaseName, m.FullAtUtc, m.FullEnabled, m.LogIntervalSeconds, m.DifferentialIntervalHours, m.MonthlyDay, m.MonthlyAtUtc,
        m.FullRetentionDays, m.DifferentialRetentionDays, m.LogRetentionDays, m.MonthlyRetentionMonths, m.RetentionEnabled, m.AutomaticEnabled);

    public static SyncStatusMessage ToMessage(this Sync.SyncStatusReport r)
    {
        var m = new SyncStatusMessage { GroupId = r.GroupId.ToString() };
        if (r.SqlReachable is { } reachable) m.SqlReachable = reachable;
        if (r.SelfFenced is { } fencedNow) m.SelfFenced = fencedNow;
        if (r.Probe is { } p)
            m.Probe = new PrimaryProbeMessage { PrimaryUnavailable = p.PrimaryUnavailable, ConsecutiveFailures = p.ConsecutiveFailures, ObservedAt = Timestamp.FromDateTimeOffset(p.ObservedAt) };
        m.Replicas.AddRange(r.Replicas.Select(x => new ReplicaStatusMessage
        {
            DatabaseName = x.DatabaseName, SqlState = x.SqlState, RestoredLsn = x.RestoredLsn is { } l ? Lsn(l) : "",
            LastRestoredBackupFinishedAt = x.LastRestoredBackupFinishedAt is { } t ? Timestamp.FromDateTimeOffset(t) : null,
            PendingFiles = x.PendingFiles, BlockReason = x.BlockReason ?? "", LastError = x.LastError ?? ""
        }));
        m.Operations.AddRange(r.Operations.Select(o => new SyncOperationMessage
        {
            DatabaseName = o.DatabaseName, Type = o.Type, FileName = o.FileName, BackupSetUuid = o.BackupSetUuid?.ToString() ?? "",
            FirstLsn = o.FirstLsn is { } f ? Lsn(f) : "", LastLsn = o.LastLsn is { } la ? Lsn(la) : "", Succeeded = o.Succeeded,
            Message = o.Message ?? "", OccurredAt = Timestamp.FromDateTimeOffset(o.OccurredAt)
        }));
        return m;
    }

    public static Sync.SyncStatusReport ToReport(this SyncStatusMessage m) => new(
        ParseGuid(m.GroupId) ?? Guid.Empty,
        m.Replicas.Select(x => new Sync.ReplicaStatusReport(x.DatabaseName, x.SqlState, OptionalLsn(x.RestoredLsn),
            x.LastRestoredBackupFinishedAt?.ToDateTimeOffset(), x.PendingFiles, Empty(x.BlockReason), Empty(x.LastError))).ToList(),
        m.Operations.Select(o => new Sync.SyncOperationReport(o.DatabaseName, o.Type, o.FileName, ParseGuid(o.BackupSetUuid),
            OptionalLsn(o.FirstLsn), OptionalLsn(o.LastLsn), o.Succeeded, Empty(o.Message), o.OccurredAt?.ToDateTimeOffset() ?? default)).ToList(),
        m.HasSqlReachable ? m.SqlReachable : null,
        m.Probe is { } p ? new Sync.PrimaryProbeReport(p.PrimaryUnavailable, p.ConsecutiveFailures, p.ObservedAt?.ToDateTimeOffset() ?? default) : null,
        m.HasSelfFenced ? m.SelfFenced : null);

    private static decimal? OptionalLsn(string v) => string.IsNullOrEmpty(v) ? null : ParseLsn(v);

    private static string Lsn(decimal v) => v.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
    private static decimal ParseLsn(string v)
        => decimal.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
    private static Guid? ParseGuid(string v) => Guid.TryParse(v, out var g) ? g : null;
    private static string? Empty(string v) => string.IsNullOrEmpty(v) ? null : v;
}
