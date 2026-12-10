using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Contracts.Monitoring;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Applications;

namespace Bonomi.BIM.Application.Monitoring;

/// <summary>Resultado guardado de uma checagem (tabela health_check_results).</summary>
public sealed record StoredHealthCheck(Guid Id, Guid ApplicationId, Guid EndpointId, HealthCheckResult Result);

public interface IApplicationRepository
{
    Task AddAsync(MonitoredApplication app, CancellationToken ct);
    Task<MonitoredApplication?> GetAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<MonitoredApplication>> ListAsync(CancellationToken ct);
    void Remove(MonitoredApplication app);
    Task AddResultAsync(StoredHealthCheck result, CancellationToken ct);
    /// <summary>Resultados do endpoint em ordem cronológica, a partir de <paramref name="since"/>, no máximo <paramref name="take"/> (os mais recentes).</summary>
    Task<IReadOnlyList<HealthCheckResult>> ListResultsAsync(Guid endpointId, DateTimeOffset since, int take, CancellationToken ct);
    Task<int> DeleteResultsBeforeAsync(DateTimeOffset before, CancellationToken ct);
    Task SaveChangesAsync(CancellationToken ct);
}

/// <summary>Resultado de uma rodada de checagens. Falha ou mudança de estado pede avaliação imediata dos alertas (SDD §18.3).</summary>
public sealed record HealthCheckRound(int Checked, int Failed, int ApplicationsChanged)
{
    public bool NeedsEvaluation => Failed > 0 || ApplicationsChanged > 0;
}

/// <summary>Faz uma checagem HTTP/HTTPS (RF117–RF119). Nunca lança: falha vira resultado com Up=false.</summary>
public interface IHealthProbe
{
    Task<HealthCheckResult> CheckAsync(HealthEndpoint endpoint, CancellationToken ct);
}

/// <summary>Aplicações e health checks (MOD-09, SDD §17.1).</summary>
public sealed class ApplicationService(IApplicationRepository apps, IAuditLog audit, IClock clock, IRealtimeNotifier? notifier = null,
    Environments.IEnvironmentDirectory? environments = null, Retention.RetentionOptions? retention = null)
{
    /// <summary>Resultados usados para o estado atual de cada endpoint.</summary>
    public const int StatusWindow = 10;
    /// <summary>Resultados brutos guardados (SDD §26, D35: Retention:HealthCheckDays, padrão 7).</summary>
    private readonly TimeSpan _retention = TimeSpan.FromDays((retention ?? new()).HealthCheckDays);

    public ApplicationSettingsDto Settings => new((int)_retention.TotalDays);
    private readonly IRealtimeNotifier _notifier = notifier ?? NullRealtimeNotifier.Instance;

    public async Task<IReadOnlyList<ApplicationDto>> ListAsync(CancellationToken ct)
    {
        var list = new List<ApplicationDto>();
        foreach (var a in (await apps.ListAsync(ct)).OrderBy(a => a.Name)) list.Add(await ToDtoAsync(a, ct));
        return list;
    }

    public async Task<ApplicationDto?> GetAsync(Guid id, CancellationToken ct)
        => await apps.GetAsync(id, ct) is { } a ? await ToDtoAsync(a, ct) : null;

    public async Task<ApplicationDto> CreateAsync(SaveApplicationRequest req, Actor actor, CancellationToken ct)
    {
        if (environments is not null) await environments.EnsureExistsAsync(req.EnvironmentId, ct);
        var now = clock.UtcNow;
        var app = MonitoredApplication.Create(req.Name, req.EnvironmentId, req.Description, req.SyncGroupId, req.Dependencies ?? [], now);
        app.SetEndpoints(Specs(req), now);
        await apps.AddAsync(app, ct);
        await Audit(actor, "application.create", app, $"nome={app.Name} endpoints={app.Endpoints.Count}", now, ct);
        await apps.SaveChangesAsync(ct);
        return await ToDtoAsync(app, ct);
    }

    public async Task<ApplicationDto> UpdateAsync(Guid id, SaveApplicationRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var app = await apps.GetAsync(id, ct) ?? throw new NotFoundException("Aplicação não encontrada.");
        if (environments is not null && req.EnvironmentId != app.EnvironmentId) await environments.EnsureExistsAsync(req.EnvironmentId, ct);
        app.Update(req.Name, req.EnvironmentId, req.Description, req.SyncGroupId, req.Dependencies ?? [], now);
        app.SetEndpoints(Specs(req), now);
        await Audit(actor, "application.update", app, $"endpoints={app.Endpoints.Count}", now, ct);
        await apps.SaveChangesAsync(ct);
        await _notifier.ApplicationChangedAsync(app.Id, ct);
        return await ToDtoAsync(app, ct);
    }

    public async Task DeleteAsync(Guid id, Actor actor, CancellationToken ct)
    {
        var app = await apps.GetAsync(id, ct) ?? throw new NotFoundException("Aplicação não encontrada.");
        apps.Remove(app);
        await Audit(actor, "application.delete", app, null, clock.UtcNow, ct);
        await apps.SaveChangesAsync(ct);
    }

    public async Task<ApplicationDto> ScheduleMaintenanceAsync(Guid id, ScheduleMaintenanceRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var app = await apps.GetAsync(id, ct) ?? throw new NotFoundException("Aplicação não encontrada.");
        var w = app.ScheduleMaintenance(req.StartsAt, req.EndsAt, req.Reason, actor.Name, now);
        await Audit(actor, "application.maintenance", app, $"de={w.StartsAt:O} até={w.EndsAt:O} motivo={w.Reason}", now, ct);
        await apps.SaveChangesAsync(ct);
        await _notifier.ApplicationChangedAsync(app.Id, ct);
        return await ToDtoAsync(app, ct);
    }

    public async Task<ApplicationDto> EndMaintenanceAsync(Guid id, Guid windowId, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var app = await apps.GetAsync(id, ct) ?? throw new NotFoundException("Aplicação não encontrada.");
        app.EndMaintenance(windowId, now);
        await Audit(actor, "application.maintenance.end", app, $"janela={windowId}", now, ct);
        await apps.SaveChangesAsync(ct);
        await _notifier.ApplicationChangedAsync(app.Id, ct);
        return await ToDtoAsync(app, ct);
    }

    public async Task<IReadOnlyList<HealthCheckDto>> ListChecksAsync(Guid id, Guid? endpointId, int take, CancellationToken ct)
    {
        var app = await apps.GetAsync(id, ct) ?? throw new NotFoundException("Aplicação não encontrada.");
        var result = new List<HealthCheckDto>();
        foreach (var e in app.Endpoints.Where(e => endpointId is null || e.Id == endpointId))
            result.AddRange((await apps.ListResultsAsync(e.Id, clock.UtcNow - _retention, Math.Clamp(take, 1, 1000), ct))
                .Select(r => new HealthCheckDto(e.Id, r.At, r.Up, r.StatusCode, r.DurationMs, r.Error)));
        return result.OrderByDescending(r => r.At).Take(Math.Clamp(take, 1, 1000)).ToList();
    }

    public async Task<IReadOnlyList<OutageDto>> ListOutagesAsync(Guid id, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var app = await apps.GetAsync(id, ct) ?? throw new NotFoundException("Aplicação não encontrada.");
        var list = new List<OutageDto>();
        foreach (var e in app.Endpoints)
            list.AddRange(HealthEvaluator.Outages(await apps.ListResultsAsync(e.Id, now - _retention, int.MaxValue, ct))
                .Select(o => new OutageDto(e.Id, e.Kind.ToString(), o.StartedAt, o.EndedAt, (int)o.DurationUntil(now).TotalSeconds, o.LastError)));
        return list.OrderByDescending(o => o.StartedAt).ToList();
    }

    public async Task<AvailabilityDto> AvailabilityAsync(Guid id, int days, CancellationToken ct)
    {
        var app = await apps.GetAsync(id, ct) ?? throw new NotFoundException("Aplicação não encontrada.");
        var a = await AvailabilityAsync(app, Math.Clamp(days, 1, 7), ct);
        return new AvailabilityDto(days, a.PercentOrNull, (int)a.Observed.TotalSeconds, (int)a.Down.TotalSeconds);
    }

    /// <summary>Disponibilidade da aplicação: endpoint ready, ou live na falta dele (RF124).</summary>
    private async Task<AvailabilityReport> AvailabilityAsync(MonitoredApplication app, int days, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var e = app.Endpoints.FirstOrDefault(x => x.Kind == EndpointKind.Ready) ?? app.Endpoints.FirstOrDefault(x => x.Kind == EndpointKind.Live);
        if (e is null) return new AvailabilityReport(TimeSpan.Zero, TimeSpan.Zero);
        var from = now.AddDays(-days);
        return HealthEvaluator.Availability(await apps.ListResultsAsync(e.Id, from, int.MaxValue, ct), app.Maintenance, from, now);
    }

    /// <summary>Estado atual de cada endpoint, para alertas e tela.</summary>
    public async Task<IReadOnlyList<(HealthEndpoint Endpoint, EndpointStatus Status)>> EndpointStatusesAsync(MonitoredApplication app, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var list = new List<(HealthEndpoint, EndpointStatus)>();
        foreach (var e in app.Endpoints)
            list.Add((e, HealthEvaluator.Evaluate(await apps.ListResultsAsync(e.Id, now - _retention, StatusWindow, ct), e.Settings, app.InMaintenance(now))));
        return list;
    }

    /// <summary>Checa os endpoints vencidos (a cada IntervalSeconds) e guarda os resultados. Devolve quantos checou, quantos falharam e quantas aplicações mudaram de estado.</summary>
    public async Task<HealthCheckRound> RunDueChecksAsync(IHealthProbe probe, IDictionary<Guid, DateTimeOffset> lastRun, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var due = new List<(MonitoredApplication App, HealthEndpoint Endpoint)>();
        foreach (var app in await apps.ListAsync(ct))
            foreach (var e in app.Endpoints)
                if (!lastRun.TryGetValue(e.Id, out var last) || now - last >= TimeSpan.FromSeconds(e.IntervalSeconds))
                    due.Add((app, e));

        var results = await Task.WhenAll(due.Select(async d => (d.App, d.Endpoint, Result: await probe.CheckAsync(d.Endpoint, ct))));
        var changed = new HashSet<Guid>();
        foreach (var (app, endpoint, result) in results)
        {
            lastRun[endpoint.Id] = now;
            var history = (await apps.ListResultsAsync(endpoint.Id, now - _retention, StatusWindow, ct)).ToList();
            var before = HealthEvaluator.Evaluate(history, endpoint.Settings, false).Health;
            history.Add(result);
            if (HealthEvaluator.Evaluate(history, endpoint.Settings, false).Health != before) changed.Add(app.Id);
            await apps.AddResultAsync(new StoredHealthCheck(Guid.CreateVersion7(now), app.Id, endpoint.Id, result), ct);
        }
        await apps.SaveChangesAsync(ct);
        foreach (var id in changed) await _notifier.ApplicationChangedAsync(id, ct);
        return new HealthCheckRound(results.Length, results.Count(r => !r.Result.Up), changed.Count);
    }

    public async Task<int> PurgeAsync(CancellationToken ct) => await apps.DeleteResultsBeforeAsync(clock.UtcNow - _retention, ct);

    private async Task<ApplicationDto> ToDtoAsync(MonitoredApplication app, CancellationToken ct)
    {
        var statuses = await EndpointStatusesAsync(app, ct);
        var availability = await AvailabilityAsync(app, 1, ct);
        return new ApplicationDto(app.Id, app.Name, app.EnvironmentId, app.Description, app.SyncGroupId, app.Dependencies,
            HealthEvaluator.Combine(statuses.Select(s => (s.Endpoint.Kind, s.Status.Health))).ToString(), availability.PercentOrNull,
            statuses.Select(s => new HealthEndpointDto(s.Endpoint.Id, s.Endpoint.Kind.ToString(), s.Endpoint.Url, s.Endpoint.ExpectedStatus,
                s.Endpoint.TimeoutMs, s.Endpoint.SlowMs, s.Endpoint.IntervalSeconds, s.Endpoint.AuthHeader is not null, s.Status.Health.ToString(),
                s.Status.ConsecutiveFailures, s.Status.LastDurationMs, s.Status.LastError, s.Status.LastCheckAt, s.Status.CertificateExpiresAt)).ToList(),
            app.Maintenance.Where(m => m.EndsAt > clock.UtcNow).OrderBy(m => m.StartsAt)
                .Select(m => new MaintenanceDto(m.Id, m.StartsAt, m.EndsAt, m.Reason, m.CreatedBy)).ToList(),
            app.CreatedAt);
    }

    private static IReadOnlyList<HealthEndpointSpec> Specs(SaveApplicationRequest req)
        => (req.Endpoints ?? []).Select(e => new HealthEndpointSpec(
            Enum.TryParse<EndpointKind>(e.Kind, true, out var k) ? k : throw new DomainException($"Tipo de endpoint inválido: {e.Kind}."),
            e.Url, e.ExpectedStatus, e.TimeoutMs, e.SlowMs, e.IntervalSeconds, e.AuthHeader)).ToList();

    private Task Audit(Actor actor, string action, MonitoredApplication app, string? details, DateTimeOffset now, CancellationToken ct)
        => audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, action, $"application/{app.Id}", "Success", details, now), ct);
}
