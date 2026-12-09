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
    long DataSizeBytes, long LogSizeBytes, long? LogUsedBytes, int ActiveConnections);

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
