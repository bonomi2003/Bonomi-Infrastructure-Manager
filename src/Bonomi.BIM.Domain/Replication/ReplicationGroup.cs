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
    public string? ShippingPath { get; private set; }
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
    IReadOnlyDictionary<Guid, string> ShippingPaths);

/// <summary>Grupo de sincronização (seção 13.3). Detém a geração (época) da autoridade de escrita.</summary>
public sealed class ReplicationGroup
{
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(60);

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
    public LagThresholds Lag => new(WarningLagSeconds, CriticalLagSeconds);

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
            if (!d.ShippingPaths.TryGetValue(s, out var path) || string.IsNullOrWhiteSpace(path))
                throw new DomainException("Cada secundário precisa da pasta de entrega.");
            if (path.Trim().Length > MaxPathLength) throw new DomainException("Pasta de entrega muito longa.");
        }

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
        g._members.AddRange(d.SecondaryServerIds.Select(s => new ReplicationMember(Guid.CreateVersion7(now), s, MemberRole.Secondary, d.ShippingPaths[s].Trim())));
        g.PrimaryMemberId = primary.Id;
        return g;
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
    public AuthorityLease Promote(Guid targetMemberId, FailoverValidationResult validation, long expectedGeneration, DateTimeOffset now)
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

        _members.Single(m => m.Id == PrimaryMemberId).Role = MemberRole.Fenced;
        _members.Single(m => m.Id == targetMemberId).Role = MemberRole.Primary;
        PrimaryMemberId = targetMemberId;
        Generation++;
        UpdatedAt = now;
        return IssueLease(now);
    }
}
