namespace Bonomi.BIM.Domain.Agents;

/// <summary>Lista fechada de comandos que um agente aceita (RNF023: sem comandos arbitrários).</summary>
public enum AgentCommandType
{
    CollectInventory,
    CollectMetrics,
    StartContainer,
    StopContainer,
    RestartContainer,
    BackupFull,
    BackupLog,
    TransferBackup,
    RestoreFull,
    RestoreLog,
    UpdateSqlRouting,
    FenceServer,
    PromoteReplica,
    RebuildReplica,
    RestartServer,
    DeleteDockerVolume,
    UpdateAgent,
    /// <summary>Confere que os bancos promovidos estão ONLINE e READ_WRITE (SDD §16.4).</summary>
    ValidatePrimary,
    /// <summary>Restaura o último backup em banco isolado, roda CHECKDB e apaga (CT019, SDD §18.4).</summary>
    RestoreTest,
    /// <summary>Restaura em banco novo até uma data e hora (RF074, SDD §20.3). Não toca o banco de origem.</summary>
    PointInTimeRestore,
    /// <summary>Lista as pastas dentro das raízes permitidas do agente (SDD §21.5).</summary>
    BrowseFolders,
    /// <summary>Grava e apaga um arquivo de teste na pasta de entrega (SDD §21.5).</summary>
    TestShippingPath,
    /// <summary>Remove um container parado, sem force (SDD §21.6).</summary>
    RemoveContainer,
    /// <summary>Últimas linhas do log de um container, sob demanda (SDD §24, D20).</summary>
    ContainerLogs,
    /// <summary>Volumes e redes do Docker do servidor (SDD §24, D24).</summary>
    ListDockerResources,
    /// <summary>Limites de CPU/memória e política de reinício (SDD §24, D26).</summary>
    UpdateContainer,
    /// <summary>Consultas pesadas, bloqueios ou deadlocks, sob demanda (SDD §25, D29).</summary>
    SqlDiagnostics,
    /// <summary>Desliga AUTO_CLOSE/AUTO_SHRINK e liga PAGE_VERIFY CHECKSUM (SDD §25, D27).</summary>
    SetDatabaseOption,
    /// <summary>Cria um banco novo (SDD §25, D31). O BIM nunca apaga bancos.</summary>
    CreateDatabase
}

public static class AgentCommandTypeExtensions
{
    /// <summary>Operações que exigem aprovação (seção 17).</summary>
    public static bool IsCritical(this AgentCommandType type) => type is
        AgentCommandType.PromoteReplica or AgentCommandType.FenceServer or AgentCommandType.RebuildReplica or
        AgentCommandType.RestoreFull or AgentCommandType.RestartServer or AgentCommandType.DeleteDockerVolume;
}

public enum AgentCommandStatus { Pending, Dispatched, Running, Succeeded, Failed, Expired, Cancelled }

/// <summary>Comando destinado a um agente (seção 13.5).</summary>
public sealed class AgentCommand
{
    private AgentCommand() { }

    public Guid Id { get; private set; }
    public Guid AgentId { get; private set; }
    public AgentCommandType CommandType { get; private set; }
    public string Payload { get; private set; } = "{}";
    public AgentCommandStatus Status { get; private set; }
    public int Priority { get; private set; }
    public string IdempotencyKey { get; private set; } = "";
    public Guid CorrelationId { get; private set; }
    public Guid? RequestedBy { get; private set; }
    /// <summary>Quem pediu (usuário), para histórico e auditoria (RF034).</summary>
    public string? RequestedByName { get; private set; }
    /// <summary>Alvo legível, ex.: container/api.</summary>
    public string? Target { get; private set; }
    public Guid? ApprovalId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }
    public int RetryCount { get; private set; }
    public string? Result { get; private set; }
    public string? ErrorMessage { get; private set; }

    public static AgentCommand Create(
        Guid agentId, AgentCommandType type, string payload, string idempotencyKey, Guid correlationId,
        DateTimeOffset now, TimeSpan ttl, Guid? approvalId = null, int priority = 0, Guid? requestedBy = null,
        string? requestedByName = null, string? target = null)
    {
        if (agentId == Guid.Empty) throw new DomainException("Agente é obrigatório.");
        if (string.IsNullOrWhiteSpace(idempotencyKey)) throw new DomainException("IdempotencyKey é obrigatória.");
        if (ttl <= TimeSpan.Zero) throw new DomainException("Validade do comando deve ser positiva.");
        if (type.IsCritical() && approvalId is null) throw new DomainException($"O comando {type} exige aprovação.");

        return new AgentCommand
        {
            Id = Guid.CreateVersion7(now),
            AgentId = agentId,
            CommandType = type,
            Payload = string.IsNullOrWhiteSpace(payload) ? "{}" : payload,
            IdempotencyKey = idempotencyKey.Trim(),
            CorrelationId = correlationId,
            ApprovalId = approvalId,
            Priority = priority,
            RequestedBy = requestedBy,
            RequestedByName = requestedByName,
            Target = target,
            Status = AgentCommandStatus.Pending,
            CreatedAt = now,
            ExpiresAt = now.Add(ttl)
        };
    }

    public bool IsExpired(DateTimeOffset now) => now > ExpiresAt;

    public bool IsFinished => Status is AgentCommandStatus.Succeeded or AgentCommandStatus.Failed
        or AgentCommandStatus.Expired or AgentCommandStatus.Cancelled;

    public void MarkDispatched(DateTimeOffset now)
    {
        Require(AgentCommandStatus.Pending);
        if (IsExpired(now))
        {
            Status = AgentCommandStatus.Expired;
            FinishedAt = now;
            throw new DomainException("Comando expirado.");
        }
        Status = AgentCommandStatus.Dispatched;
    }

    public void MarkRunning(DateTimeOffset now)
    {
        Require(AgentCommandStatus.Dispatched);
        Status = AgentCommandStatus.Running;
        StartedAt = now;
    }

    public void Complete(string result, DateTimeOffset now)
    {
        Require(AgentCommandStatus.Running);
        Status = AgentCommandStatus.Succeeded;
        Result = result;
        FinishedAt = now;
    }

    public void Fail(string error, DateTimeOffset now)
    {
        Require(AgentCommandStatus.Running, AgentCommandStatus.Dispatched);
        Status = AgentCommandStatus.Failed;
        ErrorMessage = error;
        FinishedAt = now;
    }

    public void Cancel(DateTimeOffset now)
    {
        Require(AgentCommandStatus.Pending);
        Status = AgentCommandStatus.Cancelled;
        FinishedAt = now;
    }

    private void Require(params AgentCommandStatus[] allowed)
    {
        if (!allowed.Contains(Status))
            throw new DomainException($"Transição inválida a partir de {Status}.");
    }
}
