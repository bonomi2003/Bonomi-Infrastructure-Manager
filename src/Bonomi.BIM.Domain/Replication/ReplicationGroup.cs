using Bonomi.BIM.Domain.Failover;

namespace Bonomi.BIM.Domain.Replication;

public enum FailoverMode { Manual, Automatic }

public enum MemberRole { Primary, Secondary, Fenced, Rebuilding }

public sealed class ReplicationMember
{
    private ReplicationMember() { }

    internal ReplicationMember(Guid id, Guid serverId, MemberRole role, string? shippingPath = null)
    {
        Id = id; ServerId = serverId; Role = role; ShippingPath = shippingPath;
    }

    public Guid Id { get; private set; }
    public Guid ServerId { get; private set; }
    public MemberRole Role { get; internal set; }
    /// <summary>Pasta de entrada do secundário, como o primário a enxerga (SDD §15.2).</summary>
    public string? ShippingPath { get; internal set; }
    /// <summary>host:porta do SQL Server como os outros agentes o enxergam (sonda de quórum e roteamento, SDD §16.2).</summary>
    public string? SqlEndpoint { get; internal set; }
    /// <summary>host:porta do receptor do agente deste servidor; preenchido, o envio para ele é direto por mTLS (SDD §23).</summary>
    public string? AgentEndpoint { get; internal set; }
}

public sealed record ReplicationGroupDefinition(
    Guid EnvironmentId,
    string Name,
    Guid PrimaryServerId,
    IReadOnlyCollection<Guid> SecondaryServerIds,
    int SynchronizationIntervalSeconds,
    LagThresholds Lag,
    FailoverMode FailoverMode,
    IReadOnlyCollection<string> Databases,
    IReadOnlyDictionary<Guid, string> ShippingPaths,
    IReadOnlyDictionary<Guid, string?>? AgentEndpoints = null);

/// <summary>Grupo de sincronização (seção 13.3). Detém a geração (época) da autoridade de escrita.</summary>
public sealed class ReplicationGroup
{
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(60);
    /// <summary>Identificador do voto do próprio BIM no quórum (SDD §16.2).</summary>
    public static readonly Guid BimVoterId = new("00000000-0000-0000-0000-0000000b1b01");
    public const int MaxWitnesses = 5;

    public const int MaxDatabases = 50;
    public const int MaxPathLength = 400;

    private readonly List<ReplicationMember> _members = new();

    private ReplicationGroup() { }

    public Guid Id { get; private set; }
    public Guid EnvironmentId { get; private set; }
    public string Name { get; private set; } = "";
    public Guid PrimaryMemberId { get; private set; }
    public long Generation { get; private set; }
    public int SynchronizationIntervalSeconds { get; private set; }
    public int WarningLagSeconds { get; private set; }
    public int CriticalLagSeconds { get; private set; }
    public FailoverMode FailoverMode { get; private set; }
    public SynchronizationState Status { get; private set; }
    public DateTimeOffset? LastSuccessfulBackupAt { get; private set; }
    public DateTimeOffset? LastSuccessfulRestoreAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public IReadOnlyList<ReplicationMember> Members => _members;
    /// <summary>Bancos sincronizados pelo grupo (RF081).</summary>
    public List<string> Databases { get; private set; } = [];
    public bool IsPaused { get; private set; }
    /// <summary>Servidores testemunha (D9): votam no quórum, não guardam dados.</summary>
    public List<Guid> WitnessServerIds { get; private set; } = [];
    public LagThresholds Lag => new(WarningLagSeconds, CriticalLagSeconds);
    /// <summary>Grupo excluído (SDD §21.4): some das listas e os agentes param de sincronizar. Histórico fica.</summary>
    public DateTimeOffset? RemovedAt { get; private set; }
    public string? RemovalReason { get; private set; }
    public bool IsRemoved => RemovedAt is not null;

    // ---- Modo operador único (SDD §39): nulo = desligado ----
    public string? SingleOperatorEnabledBy { get; private set; }
    public DateTimeOffset? SingleOperatorEnabledAt { get; private set; }
    public bool IsSingleOperator => SingleOperatorEnabledAt is not null;

    public void EnableSingleOperator(string enabledBy, DateTimeOffset now)
    {
        if (IsRemoved) throw new DomainException("Grupo excluído.");
        SingleOperatorEnabledBy = enabledBy;
        SingleOperatorEnabledAt = now;
        UpdatedAt = now;
    }

    public void DisableSingleOperator(DateTimeOffset now)
    {
        SingleOperatorEnabledBy = null;
        SingleOperatorEnabledAt = null;
        UpdatedAt = now;
    }

    // ---- Endereço SQL fixo das aplicações (SDD §41) ----
    public const int MaxSqlRoutingServers = 20;
    /// <summary>Porta em 127.0.0.1 de cada servidor de aplicação; vale com <see cref="HasSqlRouting"/>.</summary>
    public int? SqlRoutingPort { get; private set; }
    public List<Guid> SqlRoutingServerIds { get; private set; } = [];
    public bool HasSqlRouting => SqlRoutingServerIds.Count > 0;

    /// <summary>Liga o endereço fixo nos servidores informados; lista vazia desliga (D91).</summary>
    public void ConfigureSqlRouting(int port, IReadOnlyCollection<Guid> serverIds, DateTimeOffset now)
    {
        if (IsRemoved) throw new DomainException("Grupo excluído.");
        var servers = serverIds.Distinct().ToList();
        if (servers.Count > 0)
        {
            if (port is < 1024 or > 65535) throw new DomainException("A porta do endereço SQL fixo vai de 1024 a 65535.");
            if (servers.Count > MaxSqlRoutingServers) throw new DomainException($"No máximo {MaxSqlRoutingServers} servidores de aplicação.");
            if (_members.Any(m => string.IsNullOrWhiteSpace(m.SqlEndpoint)))
                throw new DomainException("Configure o endpoint SQL de cada membro do grupo antes de ligar o endereço fixo.");
            foreach (var m in _members) CheckRoutable(m.SqlEndpoint!, port);
        }
        SqlRoutingPort = servers.Count > 0 ? port : null;
        SqlRoutingServerIds = servers;
        UpdatedAt = now;
    }

    /// <summary>O endpoint é usado a partir de outros servidores e não pode voltar para a própria porta fixa.</summary>
    private static void CheckRoutable(string endpoint, int routingPort)
    {
        var i = endpoint.LastIndexOf(':');
        var host = endpoint[..i];
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.StartsWith("127.", StringComparison.Ordinal))
            throw new DomainException($"O endpoint SQL '{endpoint}' só vale no próprio servidor. Use o IP que os outros servidores alcançam.");
        if (endpoint[(i + 1)..] == routingPort.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new DomainException($"O endpoint SQL '{endpoint}' usa a mesma porta do endereço fixo. Escolha outra porta.");
    }

    // ---- Failover automático (SDD §22) ----
    public int? AutoDetectionSeconds { get; private set; }
    public int? AutoMaxDataLossSeconds { get; private set; }
    public int? AutoCooldownMinutes { get; private set; }
    public Guid? AutoPreferredTargetMemberId { get; private set; }
    public string? AutomaticEnabledBy { get; private set; }
    public DateTimeOffset? AutomaticEnabledAt { get; private set; }
    /// <summary>Desde quando todos os votantes dizem que o primário caiu (unanimidade contínua).</summary>
    public DateTimeOffset? SuspectedSince { get; private set; }

    public AutomaticFailoverPolicy? AutomaticPolicy => AutoDetectionSeconds is { } d && AutoMaxDataLossSeconds is { } l && AutoCooldownMinutes is { } c
        ? new AutomaticFailoverPolicy(d, l, c, AutoPreferredTargetMemberId) : null;

    /// <summary>Liga o automático: é uma pré-aprovação (§22.2). Exige testemunha e endpoints SQL de todos os membros ativos.</summary>
    public void EnableAutomaticFailover(AutomaticFailoverPolicy policy, string enabledBy, DateTimeOffset now)
    {
        if (IsRemoved) throw new DomainException("Grupo excluído.");
        policy.Validate();
        if (WitnessServerIds.Count == 0) throw new DomainException("O failover automático exige ao menos uma testemunha.");
        if (_members.Where(m => m.Role is MemberRole.Primary or MemberRole.Secondary).Any(m => string.IsNullOrWhiteSpace(m.SqlEndpoint)))
            throw new DomainException("Configure o endpoint SQL do primário e de cada secundário antes de ligar o automático.");
        if (!_members.Any(m => m.Role == MemberRole.Secondary)) throw new DomainException("O grupo não tem secundário para promover.");
        if (policy.PreferredTargetMemberId is { } t && !IsSecondary(t)) throw new DomainException("O alvo preferido precisa ser um secundário do grupo.");
        FailoverMode = FailoverMode.Automatic;
        AutoDetectionSeconds = policy.DetectionSeconds;
        AutoMaxDataLossSeconds = policy.MaxDataLossSeconds;
        AutoCooldownMinutes = policy.CooldownMinutes;
        AutoPreferredTargetMemberId = policy.PreferredTargetMemberId;
        AutomaticEnabledBy = string.IsNullOrWhiteSpace(enabledBy) ? "?" : enabledBy.Trim();
        AutomaticEnabledAt = now;
        UpdatedAt = now;
    }

    public void DisableAutomaticFailover(DateTimeOffset now)
    {
        FailoverMode = FailoverMode.Manual;
        ClearSuspect();
        AutomaticLastState = null;
        UpdatedAt = now;
    }

    /// <summary>Último estado do decisor, para auditar só as mudanças (SDD §22.3).</summary>
    public string? AutomaticLastState { get; private set; }

    public bool SetAutomaticState(string state)
    {
        if (AutomaticLastState == state) return false;
        AutomaticLastState = state;
        return true;
    }

    /// <summary>Marca o início da suspeita (mantém o primeiro instante). Devolve true se começou agora.</summary>
    public bool MarkSuspect(DateTimeOffset now)
    {
        if (SuspectedSince is not null) return false;
        SuspectedSince = now;
        return true;
    }

    public bool ClearSuspect()
    {
        PrimarySelfFencedAt = null;
        if (SuspectedSince is null) return false;
        SuspectedSince = null;
        return true;
    }

    /// <summary>Quando o agente do primário confirmou o auto-isolamento (SDD §22.1, barreira 3).</summary>
    public DateTimeOffset? PrimarySelfFencedAt { get; private set; }

    public void RecordPrimarySelfFence(bool fenced, DateTimeOffset now)
    {
        if (!fenced) PrimarySelfFencedAt = null;
        else PrimarySelfFencedAt ??= now;
    }

    public static ReplicationGroup Create(ReplicationGroupDefinition d, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(d.Name)) throw new DomainException("Nome do grupo é obrigatório.");
        if (d.SecondaryServerIds.Count == 0) throw new DomainException("O grupo precisa de ao menos um secundário.");
        if (d.SecondaryServerIds.Contains(d.PrimaryServerId)) throw new DomainException("Primário não pode ser também secundário.");
        if (d.SecondaryServerIds.Distinct().Count() != d.SecondaryServerIds.Count) throw new DomainException("Secundários duplicados.");
        if (d.SynchronizationIntervalSeconds <= 0) throw new DomainException("Intervalo de sincronização inválido.");
        if (d.Databases.Any(string.IsNullOrWhiteSpace)) throw new DomainException("Nome de banco vazio.");
        var databases = d.Databases.Select(n => n.Trim()).DistinctBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        if (databases.Count == 0) throw new DomainException("O grupo precisa de ao menos um banco.");
        if (databases.Count > MaxDatabases) throw new DomainException($"No máximo {MaxDatabases} bancos por grupo.");
        if (databases.Any(n => n.Length > 128)) throw new DomainException("Nome de banco acima de 128 caracteres.");
        foreach (var s in d.SecondaryServerIds)
        {
            var direct = !string.IsNullOrWhiteSpace(d.AgentEndpoints?.GetValueOrDefault(s));
            if (!d.ShippingPaths.TryGetValue(s, out var path) || string.IsNullOrWhiteSpace(path))
            {
                if (direct) continue; // envio direto: a pasta é a de entrada do próprio agente (SDD §23)
                throw new DomainException("Cada secundário precisa da pasta de entrega ou do endpoint do agente.");
            }
            if (path.Trim().Length > MaxPathLength) throw new DomainException("Pasta de entrega muito longa.");
        }
        foreach (var e in d.AgentEndpoints ?? new Dictionary<Guid, string?>()) CheckAgentEndpoint(e.Value);

        var g = new ReplicationGroup
        {
            Id = Guid.CreateVersion7(now),
            EnvironmentId = d.EnvironmentId,
            Name = d.Name.Trim(),
            Generation = 1,
            SynchronizationIntervalSeconds = d.SynchronizationIntervalSeconds,
            WarningLagSeconds = d.Lag.WarningSeconds,
            CriticalLagSeconds = d.Lag.CriticalSeconds,
            FailoverMode = d.FailoverMode,
            Status = SynchronizationState.Initializing,
            Databases = databases,
            CreatedAt = now,
            UpdatedAt = now
        };
        var primary = new ReplicationMember(Guid.CreateVersion7(now), d.PrimaryServerId, MemberRole.Primary);
        g._members.Add(primary);
        g._members.AddRange(d.SecondaryServerIds.Select(s => new ReplicationMember(Guid.CreateVersion7(now), s, MemberRole.Secondary,
            d.ShippingPaths.TryGetValue(s, out var p) && !string.IsNullOrWhiteSpace(p) ? p.Trim() : null)));
        foreach (var m in g._members)
            if (d.AgentEndpoints?.GetValueOrDefault(m.ServerId) is { } ae && !string.IsNullOrWhiteSpace(ae)) m.AgentEndpoint = ae.Trim();
        g.PrimaryMemberId = primary.Id;
        return g;
    }

    /// <summary>
    /// SDD §35 (D70): novo secundário num grupo existente. Os outros membros e a geração não mudam; o novo começa
    /// pelos completos que o primário já envia (desde o penúltimo completo).
    /// </summary>
    public ReplicationMember AddSecondary(Guid serverId, string? shippingPath, string? agentEndpoint, DateTimeOffset now)
    {
        if (IsRemoved) throw new DomainException("Grupo excluído.");
        if (_members.Any(m => m.ServerId == serverId)) throw new DomainException("Este servidor já faz parte do grupo.");
        if (WitnessServerIds.Contains(serverId)) throw new DomainException("Este servidor é testemunha do grupo.");
        var endpoint = string.IsNullOrWhiteSpace(agentEndpoint) ? null : agentEndpoint.Trim();
        CheckAgentEndpoint(endpoint);
        var path = string.IsNullOrWhiteSpace(shippingPath) ? null : shippingPath.Trim();
        if (path is null && endpoint is null) throw new DomainException("Informe a pasta de entrega ou o endpoint do agente.");
        if (path?.Length > MaxPathLength) throw new DomainException("Pasta de entrega muito longa.");
        var m = new ReplicationMember(Guid.CreateVersion7(now), serverId, MemberRole.Secondary, path) { AgentEndpoint = endpoint };
        _members.Add(m);
        UpdatedAt = now;
        return m;
    }

    public ReplicationMember? MemberFor(Guid serverId) => _members.FirstOrDefault(m => m.ServerId == serverId);

    /// <summary>Pausa a aplicação de logs nos secundários (RF092). Devolve false se já estava pausado.</summary>
    public bool Pause(DateTimeOffset now)
    {
        if (IsPaused) return false;
        IsPaused = true;
        UpdatedAt = now;
        return true;
    }

    public bool Resume(DateTimeOffset now)
    {
        if (!IsPaused) return false;
        IsPaused = false;
        UpdatedAt = now;
        return true;
    }

    public void RecordProgress(DateTimeOffset? lastRestoreAt, DateTimeOffset now)
    {
        if (lastRestoreAt is { } at && (LastSuccessfulRestoreAt is null || at > LastSuccessfulRestoreAt)) LastSuccessfulRestoreAt = at;
        UpdatedAt = now;
    }

    /// <summary>Votantes do quórum: o BIM, cada secundário e cada testemunha (RF107).</summary>
    public IReadOnlyCollection<Guid> VoterIds
        => [BimVoterId, .. _members.Where(m => m.Role == MemberRole.Secondary).Select(m => m.ServerId), .. WitnessServerIds];

    /// <summary>Endpoint de escrita publicado para as aplicações (RF108, D8).</summary>
    public string? WriteEndpoint => _members.FirstOrDefault(m => m.Id == PrimaryMemberId)?.SqlEndpoint;

    public void ConfigureFailover(IReadOnlyDictionary<Guid, string> sqlEndpoints, IReadOnlyCollection<Guid> witnessServerIds, DateTimeOffset now,
        IReadOnlyDictionary<Guid, string?>? agentEndpoints = null)
    {
        foreach (var (serverId, endpoint) in agentEndpoints ?? new Dictionary<Guid, string?>())
        {
            if (MemberFor(serverId) is null) throw new DomainException("Endpoint informado para um servidor fora do grupo.");
            CheckAgentEndpoint(endpoint);
        }
        foreach (var (serverId, endpoint) in sqlEndpoints)
        {
            if (MemberFor(serverId) is null) throw new DomainException("Endpoint informado para um servidor fora do grupo.");
            if (!IsValidEndpoint(endpoint)) throw new DomainException($"Endpoint SQL inválido: '{endpoint}'. Use host:porta.");
            if (HasSqlRouting) CheckRoutable(endpoint.Trim(), SqlRoutingPort!.Value);
        }
        var witnesses = witnessServerIds.Distinct().ToList();
        if (witnesses.Count > MaxWitnesses) throw new DomainException($"No máximo {MaxWitnesses} testemunhas.");
        if (witnesses.Any(w => MemberFor(w) is not null)) throw new DomainException("Uma testemunha não pode ser membro do grupo.");

        foreach (var (serverId, endpoint) in sqlEndpoints) MemberFor(serverId)!.SqlEndpoint = endpoint.Trim();
        foreach (var (serverId, endpoint) in agentEndpoints ?? new Dictionary<Guid, string?>())
            MemberFor(serverId)!.AgentEndpoint = string.IsNullOrWhiteSpace(endpoint) ? null : endpoint.Trim();
        WitnessServerIds = witnesses;
        UpdatedAt = now;
    }

    private static void CheckAgentEndpoint(string? endpoint)
    {
        if (!string.IsNullOrWhiteSpace(endpoint) && !IsValidEndpoint(endpoint.Trim()))
            throw new DomainException($"Endpoint do agente inválido: '{endpoint}'. Use host:porta (ex.: agent02:8444).");
    }

    public static bool IsValidEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 255) return false;
        var i = endpoint.LastIndexOf(':');
        if (i <= 0) return false;
        var host = endpoint[..i];
        return int.TryParse(endpoint[(i + 1)..], out var port) && port is > 0 and <= 65535
            && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    }

    /// <summary>Reconstrução (RF110): o membro isolado volta como secundário, recebendo do primário atual.</summary>
    public void Rebuild(Guid memberId, string shippingPath, DateTimeOffset now)
    {
        var m = _members.SingleOrDefault(x => x.Id == memberId) ?? throw new DomainException("Membro não encontrado.");
        if (m.Role == MemberRole.Secondary && m.ShippingPath == (string.IsNullOrWhiteSpace(shippingPath) ? null : shippingPath.Trim())) return; // idempotente
        if (m.Role != MemberRole.Fenced) throw new DomainException("Só um membro isolado (Fenced) é reconstruído.");
        if ((string.IsNullOrWhiteSpace(shippingPath) && m.AgentEndpoint is null) || shippingPath?.Trim().Length > MaxPathLength)
            throw new DomainException("Pasta de entrega inválida.");
        m.Role = MemberRole.Secondary;
        m.ShippingPath = string.IsNullOrWhiteSpace(shippingPath) ? null : shippingPath.Trim();
        UpdatedAt = now;
    }

    /// <summary>Corrige a pasta de entrega de um secundário (SDD §21.4). O primário reenvia tudo para a pasta nova.</summary>
    public bool ChangeShippingPath(Guid memberId, string shippingPath, DateTimeOffset now) => ChangeShippingPath(memberId, shippingPath, now, KeepEndpoint);

    private const string KeepEndpoint = "\0keep";

    /// <summary>Pasta e modo de envio (SDD §23): com <paramref name="agentEndpoint"/> o envio é direto; nulo volta à pasta compartilhada.</summary>
    public bool ChangeShippingPath(Guid memberId, string shippingPath, DateTimeOffset now, string? agentEndpoint)
    {
        if (IsRemoved) throw new DomainException("Grupo excluído.");
        var m = _members.SingleOrDefault(x => x.Id == memberId) ?? throw new DomainException("Membro não encontrado.");
        if (m.Role != MemberRole.Secondary) throw new DomainException("Só um secundário tem pasta de entrega.");
        var endpoint = ReferenceEquals(agentEndpoint, KeepEndpoint) ? m.AgentEndpoint
            : string.IsNullOrWhiteSpace(agentEndpoint) ? null : agentEndpoint.Trim();
        if (!ReferenceEquals(agentEndpoint, KeepEndpoint)) CheckAgentEndpoint(endpoint);
        if (string.IsNullOrWhiteSpace(shippingPath) && endpoint is null) throw new DomainException("Pasta de entrega inválida.");
        if (shippingPath?.Trim().Length > MaxPathLength) throw new DomainException("Pasta de entrega inválida.");
        var path = string.IsNullOrWhiteSpace(shippingPath) ? null : shippingPath.Trim();
        if (m.ShippingPath == path && m.AgentEndpoint == endpoint) return false;
        m.ShippingPath = path;
        m.AgentEndpoint = endpoint;
        UpdatedAt = now;
        return true;
    }

    public void Remove(string reason, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new DomainException("Informe o motivo da exclusão.");
        if (IsRemoved) return;
        if (HasSqlRouting) throw new DomainException("Aplicações usam o endereço SQL fixo deste grupo. Desligue-o em Failover antes de excluir.");
        RemovedAt = now;
        RemovalReason = reason.Trim().Length > 500 ? reason.Trim()[..500] : reason.Trim();
        UpdatedAt = now;
    }

    public bool IsSecondary(Guid memberId) => _members.Any(m => m.Id == memberId && m.Role == MemberRole.Secondary);

    public void UpdateStatus(SynchronizationState state, DateTimeOffset now)
    {
        Status = state;
        UpdatedAt = now;
    }

    /// <summary>Emite (ou renova) a autorização de escrita do primário atual para a geração corrente.</summary>
    public AuthorityLease IssueLease(DateTimeOffset now, TimeSpan? duration = null)
        => new(PrimaryMemberId, Generation, now, now.Add(duration ?? DefaultLeaseDuration));

    /// <summary>Somente o primário da geração corrente, com autorização válida, pode escrever (RF105, CT013).</summary>
    public bool AuthorizesWrite(AuthorityLease lease, DateTimeOffset now)
        => lease.Generation == Generation && lease.MemberId == PrimaryMemberId && now <= lease.ExpiresAt;

    /// <summary>
    /// Promove a réplica. Idempotente para a mesma geração base (CT024): repetir a chamada após a promoção
    /// devolve a autorização vigente sem nova promoção.
    /// </summary>
    public AuthorityLease Promote(Guid targetMemberId, FailoverValidationResult validation, long expectedGeneration, DateTimeOffset now,
        string? formerPrimaryShippingPath = null, bool planned = false)
    {
        if (Generation == expectedGeneration + 1 && PrimaryMemberId == targetMemberId)
            return IssueLease(now);

        if (!validation.IsAllowed)
            throw new DomainException("Promoção bloqueada: " + string.Join(", ", validation.Reasons));
        if (validation.GroupId != Id || validation.TargetMemberId != targetMemberId || validation.Generation != expectedGeneration)
            throw new DomainException("A validação não corresponde a esta promoção.");
        if (Generation != expectedGeneration)
            throw new DomainException($"Geração desatualizada: esperada {expectedGeneration}, atual {Generation}.");
        if (!IsSecondary(targetMemberId))
            throw new DomainException("O alvo não é um secundário do grupo.");

        // Troca planejada: o antigo primário já está RESTORING (tail-log) e segue como secundário. Senão fica isolado (CT013).
        // Envio direto (SDD §23): sem pasta, o antigo primário recebe pelo seu recebedor mTLS.
        var former = _members.Single(m => m.Id == PrimaryMemberId);
        var hasFolder = !string.IsNullOrWhiteSpace(formerPrimaryShippingPath);
        if (planned && !hasFolder && former.AgentEndpoint is null)
            throw new DomainException("Troca planejada sem pasta de entrega nem endereço de agente para o antigo primário.");
        if (hasFolder) { former.Role = MemberRole.Secondary; former.ShippingPath = formerPrimaryShippingPath!.Trim(); }
        else if (planned) { former.Role = MemberRole.Secondary; former.ShippingPath = null; }
        else former.Role = MemberRole.Fenced;
        _members.Single(m => m.Id == targetMemberId).Role = MemberRole.Primary;
        PrimaryMemberId = targetMemberId;
        Generation++;
        UpdatedAt = now;
        return IssueLease(now);
    }
}
