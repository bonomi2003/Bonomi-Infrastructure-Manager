using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.Application.Retention;

/// <summary>Limites de retenção (RNF016, seção 23). Configuráveis em Retention:*, nunca abaixo das metas.</summary>
public sealed class RetentionOptions
{
    public int DetailedMetricsDays { get; set; } = 30;
    public int ConsolidatedMetricsDays { get; set; } = 365;
    public int OperationsDays { get; set; } = 90;
    /// <summary>Resultados brutos dos health checks (SDD §26, D35).</summary>
    public int HealthCheckDays { get; set; } = 7;

    public void Validate()
    {
        if (DetailedMetricsDays < 30) throw new ArgumentException("Retention:DetailedMetricsDays deve ser pelo menos 30 (seção 23).");
        if (ConsolidatedMetricsDays < 365) throw new ArgumentException("Retention:ConsolidatedMetricsDays deve ser pelo menos 365 (seção 23).");
        if (OperationsDays < 1) throw new ArgumentException("Retention:OperationsDays deve ser positivo.");
        if (HealthCheckDays is < 1 or > 90) throw new ArgumentException("Retention:HealthCheckDays deve ficar entre 1 e 90.");
    }
}

public interface IRetentionRepository
{
    Task<DateTimeOffset?> GetLatestRollupHourAsync(CancellationToken ct);
    Task<DateTimeOffset?> GetOldestSampleAsync(CancellationToken ct);
    Task<IReadOnlyList<ServerMetricSample>> ListSamplesAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
    /// <summary>Insere ou substitui (servidor, hora).</summary>
    Task UpsertRollupsAsync(IReadOnlyList<ServerMetricHourly> rollups, CancellationToken ct);
    Task<int> DeleteSamplesBeforeAsync(DateTimeOffset before, CancellationToken ct);
    Task<int> DeleteRollupsBeforeAsync(DateTimeOffset before, CancellationToken ct);
    /// <summary>Comandos de agente concluídos, operações de sincronização e envios de notificação encerrados.</summary>
    Task<int> DeleteOperationsBeforeAsync(DateTimeOffset before, CancellationToken ct);
}

public sealed record RetentionResult(int HoursConsolidated, int DetailedMetricsDeleted, int ConsolidatedMetricsDeleted, int OperationsDeleted);

/// <summary>
/// Consolida horas completas e só então apaga o detalhe antigo (SDD §18.2). As últimas 3 horas consolidadas são
/// recalculadas a cada rodada para incluir amostras que chegaram atrasadas da fila local do agente.
/// A auditoria nunca é apagada aqui (D15).
/// </summary>
public sealed class RetentionService(IRetentionRepository repo, IClock clock, RetentionOptions options)
{
    public static readonly TimeSpan Recompute = TimeSpan.FromHours(2);

    public async Task<RetentionResult> RunAsync(CancellationToken ct)
    {
        options.Validate();
        var now = clock.UtcNow;
        var currentHour = MetricRollup.HourOf(now);
        var latest = await repo.GetLatestRollupHourAsync(ct);
        var from = latest is { } l ? l - Recompute : await repo.GetOldestSampleAsync(ct) is { } o ? MetricRollup.HourOf(o) : currentHour;

        var hours = 0;
        for (var start = from; start < currentHour; start = start.AddDays(1))
        {
            var end = start.AddDays(1) < currentHour ? start.AddDays(1) : currentHour;
            var rollups = MetricRollup.Aggregate(await repo.ListSamplesAsync(start, end, ct)).ToList();
            if (rollups.Count > 0) await repo.UpsertRollupsAsync(rollups, ct);
            hours += rollups.Select(r => r.Hour).Distinct().Count();
        }

        var detailed = await repo.DeleteSamplesBeforeAsync(now.AddDays(-options.DetailedMetricsDays), ct);
        var consolidated = await repo.DeleteRollupsBeforeAsync(now.AddDays(-options.ConsolidatedMetricsDays), ct);
        var operations = await repo.DeleteOperationsBeforeAsync(now.AddDays(-options.OperationsDays), ct);
        return new RetentionResult(hours, detailed, consolidated, operations);
    }
}
