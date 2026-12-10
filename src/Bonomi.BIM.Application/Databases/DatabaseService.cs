using System.Globalization;
using System.Text.Json;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Agents;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Databases;
using Bonomi.BIM.Contracts.Docker;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Databases;
using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.Application.Databases;

public interface IDatabaseRepository
{
    Task<IReadOnlyList<SqlDatabase>> ListAsync(Guid? serverId, CancellationToken ct);
    Task<SqlDatabase?> GetAsync(Guid id, CancellationToken ct);
    Task AddRangeAsync(IEnumerable<SqlDatabase> databases, CancellationToken ct);
    void RemoveRange(IEnumerable<SqlDatabase> databases);
    Task AddBackupAsync(BackupRecord backup, CancellationToken ct);
    Task<IReadOnlyList<BackupRecord>> ListBackupsAsync(Guid databaseId, int take, CancellationToken ct);
    Task<bool> BackupExistsAsync(Guid databaseId, Guid backupSetUuid, CancellationToken ct);
    Task<IReadOnlyList<BackupPolicySettings>> ListPoliciesAsync(Guid? serverId, CancellationToken ct);
    Task AddPolicyAsync(BackupPolicySettings policy, CancellationToken ct);
}

/// <summary>Bancos SQL Server e backups (MOD-05, MOD-06, SDD §14).</summary>
public sealed class DatabaseService(
    IServerRepository servers, IDatabaseRepository databases, IAgentCommandRepository commands, IAuditLog audit, IClock clock,
    IRealtimeNotifier? notifier = null)
{
    public static readonly TimeSpan BackupCommandTtl = TimeSpan.FromMinutes(15);
    /// <summary>Backups considerados na análise da cadeia: cobre um dia de logs a cada 30 s com folga.</summary>
    public const int ChainWindow = 5000;
    private readonly IRealtimeNotifier _notifier = notifier ?? NullRealtimeNotifier.Instance;

    public async Task ReportDatabasesAsync(Guid agentId, string thumbprint, IReadOnlyList<DatabaseReport> reported, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var server = await servers.AuthenticateCertificateAsync(agentId, thumbprint, now, ct);
        var change = DatabaseInventory.Reconcile(server.Id, await databases.ListAsync(server.Id, ct),
            reported.Select(r => new DatabaseSnapshot(r.InstanceName, r.Version, r.Edition, r.EngineEdition, r.Name, r.State, r.RecoveryModel,
                r.DataSizeBytes, r.LogSizeBytes, r.LogUsedBytes, r.ActiveConnections)).ToList(), now);
        await databases.AddRangeAsync(change.Added, ct);
        databases.RemoveRange(change.Removed);
        await servers.SaveChangesAsync(ct);
        await _notifier.DatabasesChangedAsync(server.Id, ct);
    }

    public async Task<Guid> ReportBackupAsync(Guid agentId, string thumbprint, BackupReport r, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var server = await servers.AuthenticateCertificateAsync(agentId, thumbprint, now, ct);
        var db = (await databases.ListAsync(server.Id, ct)).FirstOrDefault(d =>
                     string.Equals(d.Name, r.DatabaseName, StringComparison.OrdinalIgnoreCase)
                     && (string.IsNullOrEmpty(r.InstanceName) || string.Equals(d.InstanceName, r.InstanceName, StringComparison.OrdinalIgnoreCase)))
                 ?? throw new DomainException($"Banco '{r.DatabaseName}' desconhecido; envie o inventário antes do backup.");
        var type = r.BackupType switch
        {
            "Full" => BackupType.Full,
            "TransactionLog" => BackupType.TransactionLog,
            "Differential" => BackupType.Differential,
            "Monthly" => BackupType.Monthly,
            _ => throw new DomainException($"Tipo de backup não suportado: {r.BackupType}")
        };

        if (r.Succeeded && r.BackupSetUuid is { } setId && await databases.BackupExistsAsync(db.Id, setId, ct))
            return Guid.Empty; // reenvio do mesmo backup: idempotente

        var record = r.Succeeded
            ? BackupRecord.Succeeded(db.Id, server.Id, type, new BackupDetails(r.FileName ?? "", r.FilePath ?? "", r.SizeBytes, r.Sha256 ?? "",
                r.FirstLsn, r.LastLsn, r.CheckpointLsn, r.DatabaseBackupLsn, r.RecoveryForkId ?? Guid.Empty, r.FirstRecoveryForkId ?? Guid.Empty,
                r.BackupSetUuid ?? Guid.Empty, r.StartedAt, r.FinishedAt), r.CommandId, now)
            : BackupRecord.Failed(db.Id, server.Id, type, r.Error ?? "", r.CommandId, now);
        if (r.Succeeded && r.TransferError is { } transferError) record.MarkTransferFailed(transferError);

        await databases.AddBackupAsync(record, ct);
        await audit.RecordAsync(new AuditRecord($"agent/{agentId}", "mtls", AuditAction(type), $"server/{server.Id}/database/{db.Name}",
            record.Status == BackupRecordStatus.Verified ? "Success" : "Failed",
            record.Status == BackupRecordStatus.Verified
                ? $"arquivo={record.FileName} sha256={record.Sha256} lsn={Lsn(record.FirstLsn)}-{Lsn(record.LastLsn)}"
                : $"erro={record.ErrorMessage}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.BackupRecordedAsync(ToDto(record, db.Name), ct);
        await _notifier.DatabasesChangedAsync(server.Id, ct);
        return record.Id;
    }

    public async Task<IReadOnlyList<DatabaseDto>> ListDatabasesAsync(Guid? serverId, CancellationToken ct)
    {
        var names = new Dictionary<Guid, string>();
        var result = new List<DatabaseDto>();
        foreach (var d in await databases.ListAsync(serverId, ct))
        {
            if (!names.TryGetValue(d.ServerId, out var name)) names[d.ServerId] = name = (await servers.GetAsync(d.ServerId, ct))?.Name ?? "";
            result.Add(await ToDtoAsync(d, name, ct));
        }
        return result.OrderBy(d => d.ServerName).ThenBy(d => d.Name).ToList();
    }

    public async Task<DatabaseDto?> GetDatabaseAsync(Guid id, CancellationToken ct)
        => await databases.GetAsync(id, ct) is { } d ? await ToDtoAsync(d, (await servers.GetAsync(d.ServerId, ct))?.Name ?? "", ct) : null;

    public async Task<IReadOnlyList<BackupDto>> ListBackupsAsync(Guid databaseId, int take, CancellationToken ct)
    {
        var db = await databases.GetAsync(databaseId, ct) ?? throw new NotFoundException("Banco não encontrado.");
        return (await databases.ListBackupsAsync(databaseId, Math.Clamp(take, 1, 500), ct)).Select(b => ToDto(b, db.Name)).ToList();
    }

    public async Task<OperationAcceptedDto> RequestBackupAsync(Guid databaseId, string type, string? idempotencyKey, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var (commandType, backupType) = type switch
        {
            "Full" => (AgentCommandType.BackupFull, BackupType.Full),
            "Log" => (AgentCommandType.BackupLog, BackupType.TransactionLog),
            _ => throw new DomainException("Tipo de backup deve ser Full ou Log.")
        };
        var db = await databases.GetAsync(databaseId, ct) ?? throw new NotFoundException("Banco não encontrado.");
        var server = await servers.GetAsync(db.ServerId, ct) ?? throw new NotFoundException("Servidor não encontrado.");
        if (server.Agent is not { IsRevoked: false, CertificateThumbprint: not null } agent)
            throw new ConflictException("O agente deste servidor não está apto a receber comandos.");

        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.CreateVersion7(now).ToString() : idempotencyKey.Trim();
        if (key.Length > 100) throw new DomainException("Idempotency-Key deve ter até 100 caracteres.");
        if (await commands.FindByIdempotencyKeyAsync(agent.Id, key, ct) is { } existing)
            return new(existing.Id, existing.Status.ToString(), existing.CommandType.ToString(), "Operação encaminhada para execução.");

        if (backupType == BackupType.TransactionLog && db.RecoveryModel != RecoveryModel.Full)
            throw new ConflictException($"Backup de log exige modelo de recuperação FULL; o banco está em {db.RecoveryModel}.");
        if (!string.Equals(db.State, "ONLINE", StringComparison.OrdinalIgnoreCase))
            throw new ConflictException($"O banco está {db.State}.");

        var command = AgentCommand.Create(agent.Id, commandType, JsonSerializer.Serialize(new { database = db.Name, instance = db.InstanceName }),
            key, Guid.CreateVersion7(now), now, BackupCommandTtl, requestedByName: actor.Name, target: $"database/{db.Name}");
        await commands.AddAsync(command, ct);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, AuditAction(backupType), $"server/{server.Id}/database/{db.Name}",
            "Requested", $"operation={command.Id}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.OperationChangedAsync(new OperationDto(command.Id, server.Id, command.CommandType.ToString(), command.Status.ToString(),
            command.Target, command.RequestedByName, command.CreatedAt, null, null, null), ct);
        return new(command.Id, command.Status.ToString(), command.CommandType.ToString(), "Operação encaminhada para execução.");
    }

    public static readonly TimeSpan RestoreTestTtl = TimeSpan.FromMinutes(30);

    /// <summary>CT019: restaura o último backup em banco isolado no mesmo servidor, roda CHECKDB e apaga (SDD §18.4).</summary>
    public async Task<OperationAcceptedDto> RequestRestoreTestAsync(Guid databaseId, string? idempotencyKey, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var db = await databases.GetAsync(databaseId, ct) ?? throw new NotFoundException("Banco não encontrado.");
        var server = await servers.GetAsync(db.ServerId, ct) ?? throw new NotFoundException("Servidor não encontrado.");
        if (server.Agent is not { IsRevoked: false, CertificateThumbprint: not null } agent)
            throw new ConflictException("O agente deste servidor não está apto a receber comandos.");
        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.CreateVersion7(now).ToString() : idempotencyKey.Trim();
        if (key.Length > 100) throw new DomainException("Idempotency-Key deve ter até 100 caracteres.");
        if (await commands.FindByIdempotencyKeyAsync(agent.Id, key, ct) is { } existing)
            return new(existing.Id, existing.Status.ToString(), existing.CommandType.ToString(), "Teste de restauração encaminhado.");

        var command = AgentCommand.Create(agent.Id, AgentCommandType.RestoreTest, JsonSerializer.Serialize(new { database = db.Name, instance = db.InstanceName }),
            key, Guid.CreateVersion7(now), now, RestoreTestTtl, requestedByName: actor.Name, target: $"database/{db.Name}");
        await commands.AddAsync(command, ct);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "database.restore-test", $"server/{server.Id}/database/{db.Name}",
            "Requested", $"operation={command.Id}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.OperationChangedAsync(new OperationDto(command.Id, server.Id, command.CommandType.ToString(), command.Status.ToString(),
            command.Target, command.RequestedByName, command.CreatedAt, null, null, null), ct);
        return new(command.Id, command.Status.ToString(), command.CommandType.ToString(), "Teste de restauração encaminhado.");
    }

    // ---------- Política de backup por banco (SDD §19.2) e teste de restauração semanal (§19.3) ----------

    public static readonly Actor Scheduler = new("agendador", "bim");

    public async Task<BackupPolicyDto> GetBackupPolicyAsync(Guid databaseId, CancellationToken ct)
    {
        var db = await databases.GetAsync(databaseId, ct) ?? throw new NotFoundException("Banco não encontrado.");
        return ToPolicyDto(db, await FindPolicyAsync(db, ct));
    }

    public async Task<BackupPolicyDto> SaveBackupPolicyAsync(Guid databaseId, SaveBackupPolicyRequest r, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var db = await databases.GetAsync(databaseId, ct) ?? throw new NotFoundException("Banco não encontrado.");
        var values = ToValues(r);
        var policy = await FindPolicyAsync(db, ct);
        if (policy is null)
        {
            policy = BackupPolicySettings.Create(db.ServerId, db.InstanceName, db.Name, values, actor.Name, now);
            await databases.AddPolicyAsync(policy, ct);
        }
        else policy.Apply(values, actor.Name, now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "database.backup-policy", $"server/{db.ServerId}/database/{db.Name}", "Success",
            $"full={(values.FullEnabled ? values.FullAtUtc.ToString("HH:mm", CultureInfo.InvariantCulture) : "off")} log={values.LogIntervalSeconds} " +
            $"diff={values.DifferentialIntervalHours}h mensal={values.MonthlyDay} retencao={(values.RetentionEnabled ? "on" : "off")} " +
            $"teste={values.RestoreTestDay?.ToString() ?? "off"}", now), ct);
        await servers.SaveChangesAsync(ct);
        return ToPolicyDto(db, policy);
    }

    /// <summary>Políticas dos bancos deste agente (padrão para os que não têm política gravada).</summary>
    public async Task<IReadOnlyList<AgentBackupPolicy>> GetAgentBackupPoliciesAsync(Guid agentId, string thumbprint, CancellationToken ct)
    {
        var server = await servers.AuthenticateCertificateAsync(agentId, thumbprint, clock.UtcNow, ct);
        var stored = await databases.ListPoliciesAsync(server.Id, ct);
        return (await databases.ListAsync(server.Id, ct)).Select(db =>
        {
            var v = Match(stored, db)?.Values ?? BackupPolicyValues.Default;
            return new AgentBackupPolicy(db.InstanceName, db.Name, Time(v.FullAtUtc), v.FullEnabled, v.LogIntervalSeconds, v.DifferentialIntervalHours,
                v.MonthlyDay, Time(v.MonthlyAtUtc), v.FullRetentionDays, v.DifferentialRetentionDays, v.LogRetentionDays, v.MonthlyRetentionMonths,
                v.RetentionEnabled);
        }).ToList();
    }

    /// <summary>
    /// Pede o teste de restauração dos bancos cujo horário semanal passou (RF077). Só bancos ONLINE com backup completo
    /// verificado neste servidor: réplicas (RESTORING) não têm cadeia própria. Devolve quantos foram pedidos.
    /// </summary>
    public async Task<int> RequestDueRestoreTestsAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var requested = 0;
        var policies = await databases.ListPoliciesAsync(null, ct);
        foreach (var db in await databases.ListAsync(null, ct))
        {
            if (!string.Equals(db.State, "ONLINE", StringComparison.OrdinalIgnoreCase)) continue;
            var values = Match(policies, db)?.Values ?? BackupPolicyValues.Default;
            if (RestoreTestSchedule.LastSlot(values, now) is null) continue;
            var server = await servers.GetAsync(db.ServerId, ct);
            if (server?.Agent is not { IsRevoked: false, CertificateThumbprint: not null } agent) continue;
            var last = (await commands.ListByTypeAsync(agent.Id, AgentCommandType.RestoreTest, $"database/{db.Name}", 1, ct)).FirstOrDefault();
            if (!RestoreTestSchedule.IsDue(values, last?.CreatedAt, now)) continue;
            if (!(await databases.ListBackupsAsync(db.Id, ChainWindow, ct)).Any(b => b.BackupType == BackupType.Full && b.Status == BackupRecordStatus.Verified))
                continue;
            await RequestRestoreTestAsync(db.Id, $"weekly:{db.Id:N}:{RestoreTestSchedule.LastSlot(values, now):yyyyMMddHHmm}", Scheduler, ct);
            requested++;
        }
        return requested;
    }

    private async Task<BackupPolicySettings?> FindPolicyAsync(SqlDatabase db, CancellationToken ct)
        => Match(await databases.ListPoliciesAsync(db.ServerId, ct), db);

    private static BackupPolicySettings? Match(IEnumerable<BackupPolicySettings> list, SqlDatabase db)
        => list.FirstOrDefault(p => p.ServerId == db.ServerId && string.Equals(p.DatabaseName, db.Name, StringComparison.OrdinalIgnoreCase)
                                    && string.Equals(p.InstanceName, db.InstanceName, StringComparison.OrdinalIgnoreCase));

    private static string Time(TimeOnly t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static TimeOnly ParseTime(string value, string field)
        => TimeOnly.TryParseExact(value?.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? t : throw new DomainException($"{field} deve estar no formato HH:mm (UTC).");

    private static BackupPolicyValues ToValues(SaveBackupPolicyRequest r)
    {
        DayOfWeek? day = null;
        if (!string.IsNullOrWhiteSpace(r.RestoreTestDay))
            day = Enum.TryParse<DayOfWeek>(r.RestoreTestDay, true, out var d) && Enum.IsDefined(d) ? d
                : throw new DomainException("Dia do teste de restauração inválido.");
        var v = new BackupPolicyValues(ParseTime(r.FullAtUtc, "Horário do completo"), r.FullEnabled, r.LogIntervalSeconds, r.DifferentialIntervalHours,
            r.MonthlyDay, ParseTime(r.MonthlyAtUtc, "Horário do mensal"), r.FullRetentionDays, r.DifferentialRetentionDays, r.LogRetentionDays,
            r.MonthlyRetentionMonths, r.RetentionEnabled, day, ParseTime(r.RestoreTestAtUtc, "Horário do teste de restauração"));
        v.Validate();
        return v;
    }

    private static BackupPolicyDto ToPolicyDto(SqlDatabase db, BackupPolicySettings? p)
    {
        var v = p?.Values ?? BackupPolicyValues.Default;
        return new BackupPolicyDto(db.Id, db.Name, p is null, Time(v.FullAtUtc), v.FullEnabled, v.LogIntervalSeconds, v.DifferentialIntervalHours,
            v.MonthlyDay, Time(v.MonthlyAtUtc), v.FullRetentionDays, v.DifferentialRetentionDays, v.LogRetentionDays, v.MonthlyRetentionMonths,
            v.RetentionEnabled, v.RestoreTestDay?.ToString(), Time(v.RestoreTestAtUtc), p?.UpdatedAt, p?.UpdatedBy);
    }

    public async Task<IReadOnlyList<RestoreTestDto>> ListRestoreTestsAsync(Guid databaseId, int take, CancellationToken ct)
    {
        var db = await databases.GetAsync(databaseId, ct) ?? throw new NotFoundException("Banco não encontrado.");
        var server = await servers.GetAsync(db.ServerId, ct);
        if (server?.Agent is not { } agent) return [];
        var list = await commands.ListByTypeAsync(agent.Id, AgentCommandType.RestoreTest, $"database/{db.Name}", Math.Clamp(take, 1, 100), ct);
        return list.Select(ToRestoreTest).ToList();
    }

    private sealed record RestoreTestResult(string? FullFile, int? LogsApplied, DateTimeOffset? RecoveryPoint, string? CheckDb, long? Rows, int? DurationMs);

    private static RestoreTestDto ToRestoreTest(AgentCommand c)
    {
        RestoreTestResult? r = null;
        if (c.Status == AgentCommandStatus.Succeeded && !string.IsNullOrEmpty(c.Result))
            try { r = JsonSerializer.Deserialize<RestoreTestResult>(c.Result, new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
            catch (JsonException) { /* resultado antigo ou truncado: mostra só o estado */ }
        return new RestoreTestDto(c.Id, c.Status.ToString(), c.RequestedByName, c.CreatedAt, c.FinishedAt, r?.FullFile, r?.LogsApplied, r?.RecoveryPoint,
            r?.CheckDb, r?.Rows, r?.DurationMs, c.ErrorMessage);
    }

    private async Task<DatabaseDto> ToDtoAsync(SqlDatabase d, string serverName, CancellationToken ct)
    {
        var chain = BackupChainAnalyzer.Analyze(await databases.ListBackupsAsync(d.Id, ChainWindow, ct));
        var limit = d.ExpressLimit;
        return new DatabaseDto(d.Id, d.ServerId, serverName, d.InstanceName, d.Name, d.Version, d.Edition, d.IsExpress, d.State,
            d.RecoveryModel.ToString(), d.DataSizeBytes, d.LogSizeBytes, d.LogUsedBytes, d.ActiveConnections, limit.Status.ToString(), limit.UsagePercent,
            new BackupChainDto(chain.State.ToString(), chain.RecoveryPoint, chain.BrokenAfterLsn is { } b ? Lsn(b) : null, chain.LogsSinceFull,
                chain.LastFullAt, chain.LastLogAt), d.ReportedAt);
    }

    private static string AuditAction(BackupType t) => t == BackupType.Full ? "database.backup.full" : "database.backup.log";

    private static string Lsn(decimal v) => v.ToString("0", CultureInfo.InvariantCulture);

    private static BackupDto ToDto(BackupRecord b, string dbName) => new(
        b.Id, b.DatabaseId, b.ServerId, dbName, b.BackupType.ToString(), b.Status.ToString(), b.FileName == "" ? null : b.FileName, b.SizeBytes,
        b.Sha256 == "" ? null : b.Sha256, Lsn(b.FirstLsn), Lsn(b.LastLsn), b.StartedAt, b.FinishedAt, b.Duration.TotalSeconds, b.ErrorMessage, b.CommandId);
}
