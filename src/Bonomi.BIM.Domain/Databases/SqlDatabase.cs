namespace Bonomi.BIM.Domain.Databases;

public enum RecoveryModel { Unknown, Simple, BulkLogged, Full }

public static class RecoveryModels
{
    public static RecoveryModel Parse(string? raw) => (raw ?? "").Trim().ToUpperInvariant() switch
    {
        "SIMPLE" => RecoveryModel.Simple,
        "BULK_LOGGED" => RecoveryModel.BulkLogged,
        "FULL" => RecoveryModel.Full,
        _ => RecoveryModel.Unknown
    };
}

/// <summary>Banco como o agente o viu (RF049–RF055). EngineEdition 4 = Express.</summary>
public sealed record DatabaseSnapshot(
    string InstanceName, string Version, string Edition, int EngineEdition, string Name, string State, string RecoveryModel,
    long DataSizeBytes, long LogSizeBytes, long? LogUsedBytes, int ActiveConnections, DatabaseOptions? Options = null);

/// <summary>Opções e bloqueios do banco (SDD §25, D27/D28). Agentes antigos não mandam.</summary>
public sealed record DatabaseOptions(bool? AutoClose, bool? AutoShrink, string? PageVerify, int? BlockedSessions, int? LongestBlockSeconds);

/// <summary>Banco de uma instância SQL Server de um servidor monitorado.</summary>
public sealed class SqlDatabase
{
    public const int MaxNameLength = 128;
    private SqlDatabase() { }

    public Guid Id { get; private set; }
    public Guid ServerId { get; private set; }
    public string InstanceName { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Version { get; private set; } = "";
    public string Edition { get; private set; } = "";
    public bool IsExpress { get; private set; }
    public string State { get; private set; } = "";
    public RecoveryModel RecoveryModel { get; private set; }
    public long DataSizeBytes { get; private set; }
    public long LogSizeBytes { get; private set; }
    public long? LogUsedBytes { get; private set; }
    public int ActiveConnections { get; private set; }
    public DateTimeOffset ReportedAt { get; private set; }
    public bool? AutoClose { get; private set; }
    public bool? AutoShrink { get; private set; }
    public string? PageVerify { get; private set; }
    public int? BlockedSessions { get; private set; }
    public int? LongestBlockSeconds { get; private set; }

    /// <summary>Opções que pioram o banco e que o BIM sabe corrigir (D27).</summary>
    public IReadOnlyList<string> OptionWarnings
    {
        get
        {
            var list = new List<string>();
            if (AutoClose == true) list.Add("AUTO_CLOSE ligado");
            if (AutoShrink == true) list.Add("AUTO_SHRINK ligado");
            if (PageVerify is { } pv && !string.Equals(pv, "CHECKSUM", StringComparison.OrdinalIgnoreCase)) list.Add($"PAGE_VERIFY {pv}");
            return list;
        }
    }

    public bool NeedsOptionFix => OptionWarnings.Count > 0;

    internal static SqlDatabase From(Guid serverId, DatabaseSnapshot s, DateTimeOffset now)
    {
        var d = new SqlDatabase { Id = Guid.CreateVersion7(now), ServerId = serverId, InstanceName = Clip(s.InstanceName, 128), Name = Clip(s.Name.Trim(), MaxNameLength) };
        d.Apply(s, now);
        return d;
    }

    internal void Apply(DatabaseSnapshot s, DateTimeOffset now)
    {
        Version = Clip(s.Version, 50);
        Edition = Clip(s.Edition, 100);
        IsExpress = s.EngineEdition == 4;
        State = Clip(s.State, 30);
        RecoveryModel = RecoveryModels.Parse(s.RecoveryModel);
        DataSizeBytes = Math.Max(0, s.DataSizeBytes);
        LogSizeBytes = Math.Max(0, s.LogSizeBytes);
        LogUsedBytes = s.LogUsedBytes is >= 0 ? s.LogUsedBytes : null;
        ActiveConnections = Math.Max(0, s.ActiveConnections);
        ReportedAt = now;
        AutoClose = s.Options?.AutoClose;
        AutoShrink = s.Options?.AutoShrink;
        PageVerify = s.Options?.PageVerify is { Length: > 0 } pv ? Clip(pv, 40) : null;
        BlockedSessions = s.Options?.BlockedSessions is >= 0 ? s.Options.BlockedSessions : null;
        LongestBlockSeconds = s.Options?.LongestBlockSeconds is >= 0 ? s.Options.LongestBlockSeconds : null;
    }

    public ExpressLimitEvaluation ExpressLimit => ExpressLimits.Evaluate(IsExpress, DataSizeBytes);

    private static string Clip(string? v, int max) => (v ?? "").Length <= max ? v ?? "" : v![..max];
}

public sealed record DatabaseInventoryChange(IReadOnlyList<SqlDatabase> Added, IReadOnlyList<SqlDatabase> Removed);

public static class DatabaseInventory
{
    public const int MaxDatabasesPerServer = 500;

    public static DatabaseInventoryChange Reconcile(Guid serverId, IReadOnlyList<SqlDatabase> current, IReadOnlyList<DatabaseSnapshot> reported, DateTimeOffset now)
    {
        if (reported.Count > MaxDatabasesPerServer) throw new DomainException($"Inventário acima de {MaxDatabasesPerServer} bancos.");
        var comparer = StringComparer.OrdinalIgnoreCase;
        var byKey = new Dictionary<string, DatabaseSnapshot>(comparer);
        foreach (var s in reported)
        {
            if (string.IsNullOrWhiteSpace(s.Name)) throw new DomainException("Nome de banco vazio.");
            byKey.TryAdd(Key(s.InstanceName, s.Name.Trim()), s);
        }
        var known = current.ToDictionary(d => Key(d.InstanceName, d.Name), comparer);
        var added = new List<SqlDatabase>();
        foreach (var (key, s) in byKey)
        {
            if (known.TryGetValue(key, out var existing)) existing.Apply(s, now);
            else added.Add(SqlDatabase.From(serverId, s, now));
        }
        return new DatabaseInventoryChange(added, current.Where(d => !byKey.ContainsKey(Key(d.InstanceName, d.Name))).ToList());
    }

    private static string Key(string instance, string name) => $"{instance}\u0001{name}";
}

public enum ExpressLimitStatus { NotApplicable, Ok, Warning, Critical }

public sealed record ExpressLimitEvaluation(ExpressLimitStatus Status, double UsagePercent);

/// <summary>SQL Server Express: 10 GB de dados por banco (RF062). Aviso a partir de 80%, crítico a partir de 95%.</summary>
public static class ExpressLimits
{
    public const long MaxDataBytes = 10L * 1024 * 1024 * 1024;

    public static ExpressLimitEvaluation Evaluate(bool isExpress, long dataSizeBytes)
    {
        if (!isExpress) return new(ExpressLimitStatus.NotApplicable, 0);
        var pct = Math.Round(dataSizeBytes * 100.0 / MaxDataBytes, 1);
        var status = pct >= 95 ? ExpressLimitStatus.Critical : pct >= 80 ? ExpressLimitStatus.Warning : ExpressLimitStatus.Ok;
        return new(status, pct);
    }
}

/// <summary>Banco novo pedido pelo BIM (SDD §25, D31). O agente valida de novo antes de criar.</summary>
public sealed partial record NewDatabaseSpec(string Name, string RecoveryModel, string? Collation)
{
    private static readonly string[] Models = ["FULL", "SIMPLE", "BULK_LOGGED"];
    private static readonly string[] System = ["master", "model", "msdb", "tempdb", "distribution", "resource"];

    public static NewDatabaseSpec Create(string? name, string? recoveryModel, string? collation, IReadOnlyCollection<string> knownCollations,
        IEnumerable<string>? existing = null)
    {
        var n = (name ?? "").Trim();
        if (!NameRegex().IsMatch(n)) throw new DomainException("Nome do banco: só letras, números, _ e -, até 100 caracteres.");
        if (System.Contains(n, StringComparer.OrdinalIgnoreCase)) throw new DomainException("Nome reservado do SQL Server.");
        if (existing?.Contains(n, StringComparer.OrdinalIgnoreCase) == true) throw new DomainException($"Já existe um banco {n} neste servidor.");
        var model = (recoveryModel ?? "FULL").Trim().ToUpperInvariant();
        if (!Models.Contains(model)) throw new DomainException("Modelo de recuperação deve ser FULL, SIMPLE ou BULK_LOGGED.");
        var c = string.IsNullOrWhiteSpace(collation) ? null : collation.Trim();
        if (c is not null && (!CollationRegex().IsMatch(c) || (knownCollations.Count > 0 && !knownCollations.Contains(c, StringComparer.OrdinalIgnoreCase))))
            throw new DomainException("Collation desconhecida neste servidor.");
        return new NewDatabaseSpec(n, model, c);
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9_-]{1,100}$")]
    private static partial System.Text.RegularExpressions.Regex NameRegex();

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9_]{1,128}$")]
    private static partial System.Text.RegularExpressions.Regex CollationRegex();
}
