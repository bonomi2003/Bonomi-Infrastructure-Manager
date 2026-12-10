using System.Globalization;
using System.Text.Json;
using Bonomi.BIM.Contracts.Databases;

namespace Bonomi.BIM.Agent.SqlServer;

/// <summary>
/// Política de backup por banco vinda do BIM (SDD §19.2). A última resposta fica em disco: com o BIM fora do ar o agente
/// continua com ela. Sem resposta nenhuma, vale a política local (<c>FullBackupAtUtc</c>, <c>LogIntervalSeconds</c>).
/// </summary>
public sealed class BackupPolicySource(BackupPolicy fallback, string? stateFile, Func<DateTimeOffset> clock, TimeSpan refreshInterval)
{
    private Dictionary<string, BackupPolicy>? _policies;
    private DateTimeOffset? _lastRefresh;
    private bool _loaded;

    public BackupPolicy Fallback => fallback;

    public BackupPolicy For(string database)
    {
        LoadOnce();
        return _policies is not null && _policies.TryGetValue(database, out var p) ? p : fallback;
    }

    public async Task RefreshAsync(ISqlGateway gateway, CancellationToken ct)
    {
        LoadOnce();
        var now = clock();
        if (_lastRefresh is { } last && now - last < refreshInterval) return;
        _lastRefresh = now;
        IReadOnlyList<AgentBackupPolicy>? fresh;
        try { fresh = await gateway.GetBackupPoliciesAsync(ct); }
        catch (Exception ex) when (Transient.IsTransport(ex)) { return; }
        if (fresh is null) return; // BIM sem suporte a política: segue a local
        _policies = fresh.ToDictionary(p => p.DatabaseName, ToPolicy, StringComparer.OrdinalIgnoreCase);
        Save(fresh);
    }

    public static BackupPolicy ToPolicy(AgentBackupPolicy p)
        => new(Time(p.FullAtUtc), p.LogIntervalSeconds, p.DifferentialIntervalHours, p.MonthlyDay, Time(p.MonthlyAtUtc), p.FullEnabled)
        {
            FullRetentionDays = p.FullRetentionDays,
            DifferentialRetentionDays = p.DifferentialRetentionDays,
            LogRetentionDays = p.LogRetentionDays,
            MonthlyRetentionMonths = p.MonthlyRetentionMonths,
            RetentionEnabled = p.RetentionEnabled,
            AutomaticEnabled = p.AutomaticEnabled,
        };

    private static TimeOnly Time(string value) => TimeOnly.ParseExact(value, "HH:mm", CultureInfo.InvariantCulture);

    private void LoadOnce()
    {
        if (_loaded) return;
        _loaded = true;
        if (stateFile is null || !File.Exists(stateFile)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<List<AgentBackupPolicy>>(File.ReadAllText(stateFile));
            if (saved is not null) _policies = saved.ToDictionary(p => p.DatabaseName, ToPolicy, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException or FormatException) { /* arquivo corrompido: usa a local até o BIM responder */ }
    }

    private void Save(IReadOnlyList<AgentBackupPolicy> policies)
    {
        if (stateFile is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(stateFile))!);
        var tmp = stateFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(policies));
        File.Move(tmp, stateFile, overwrite: true);
    }
}
