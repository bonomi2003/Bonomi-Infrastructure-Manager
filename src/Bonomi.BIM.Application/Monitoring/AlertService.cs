using System.Globalization;
using System.Text.Json;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Sync;
using Bonomi.BIM.Contracts.Monitoring;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Alerts;
using Bonomi.BIM.Domain.Applications;
using Bonomi.BIM.Domain.Replication;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.Application.Monitoring;

public interface IAlertRepository
{
    Task<IReadOnlyList<AlertRule>> ListRulesAsync(CancellationToken ct);
    Task AddRuleAsync(AlertRule rule, CancellationToken ct);
    Task<IReadOnlyList<AlertState>> ListStatesAsync(CancellationToken ct);
    Task AddStateAsync(AlertState state, CancellationToken ct);
    Task<Incident?> GetOpenIncidentAsync(string rootResource, CancellationToken ct);
    Task<Incident?> GetIncidentAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<Incident>> ListIncidentsAsync(bool? open, DateTimeOffset? since, int take, CancellationToken ct);
    Task AddIncidentAsync(Incident incident, CancellationToken ct);
    Task<IReadOnlyList<NotificationChannel>> ListChannelsAsync(CancellationToken ct);
    Task AddChannelAsync(NotificationChannel channel, CancellationToken ct);
    Task AddDeliveryAsync(NotificationDelivery delivery, CancellationToken ct);
    Task<IReadOnlyList<NotificationDelivery>> ListDueDeliveriesAsync(DateTimeOffset now, int take, CancellationToken ct);
    Task<IReadOnlyList<NotificationDelivery>> ListDeliveriesAsync(int take, CancellationToken ct);
    Task SaveChangesAsync(CancellationToken ct);
}

/// <summary>Cifra segredos de canais (Data Protection na infraestrutura).</summary>
public interface ISecretProtector
{
    string Protect(string plain);
    string Unprotect(string protectedValue);
}

public sealed record OutgoingNotification(NotificationEvent Event, string Subject, string Body, string Payload);

/// <summary>Envia por um canal; lança em caso de falha (a caixa de saída tenta de novo).</summary>
public interface INotificationSender
{
    NotificationChannelKind Kind { get; }
    Task SendAsync(IReadOnlyDictionary<string, string> settings, string? secret, OutgoingNotification message, CancellationToken ct);
}

/// <summary>Uma leitura de alerta: nível já calculado ou um valor para a janela da regra.</summary>
public sealed record AlertObservation(AlertKey Key, string RootResource, string RootName, double? Value, string Message,
    IReadOnlyList<double>? Window = null, bool Suppressed = false);

/// <summary>Regras, avaliação, incidentes e notificações (MOD-10, SDD §17.2–§17.4).</summary>
public sealed class AlertService(
    IAlertRepository alerts, IServerRepository servers, IDatabaseRepository databases, IApplicationRepository apps, SyncService sync,
    ApplicationService applications, IEnumerable<INotificationSender> senders, ISecretProtector secrets, IAuditLog audit, IClock clock,
    IRealtimeNotifier? notifier = null, Agents.IAgentCommandRepository? commands = null, Docker.IDockerRepository? docker = null,
    Acronis.IAcronisRepository? acronis = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IRealtimeNotifier _notifier = notifier ?? NullRealtimeNotifier.Instance;
    private const int MetricWindow = 60;

    // ---------- Regras ----------

    public async Task<IReadOnlyList<AlertRule>> EnsureRulesAsync(CancellationToken ct)
    {
        var rules = (await alerts.ListRulesAsync(ct)).ToList();
        var added = false;
        foreach (var d in AlertRule.Defaults().Where(d => rules.All(r => r.Key != d.Key)))
        {
            await alerts.AddRuleAsync(d, ct);
            rules.Add(d);
            added = true;
        }
        if (added) await alerts.SaveChangesAsync(ct);
        return rules;
    }

    public async Task<IReadOnlyList<AlertRuleDto>> ListRulesAsync(CancellationToken ct)
    {
        var rules = await EnsureRulesAsync(ct);
        await alerts.SaveChangesAsync(ct);
        return rules.OrderBy(r => r.Key).Select(ToDto).ToList();
    }

    public async Task<AlertRuleDto> UpdateRuleAsync(string key, UpdateAlertRuleRequest req, Actor actor, CancellationToken ct)
    {
        var rule = (await EnsureRulesAsync(ct)).FirstOrDefault(r => r.Key == key) ?? throw new NotFoundException("Regra não encontrada.");
        var before = $"{rule.Warning}/{rule.Critical}/{rule.ConsecutiveSamples}/{rule.Enabled}";
        rule.Update(req.Warning, req.Critical, req.ConsecutiveSamples, req.Enabled);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "alert.rule.update", $"alert-rule/{key}", "Success",
            $"antes={before} depois={rule.Warning}/{rule.Critical}/{rule.ConsecutiveSamples}/{rule.Enabled}", clock.UtcNow), ct);
        await alerts.SaveChangesAsync(ct);
        return ToDto(rule);
    }

    public async Task<IReadOnlyList<AlertStateDto>> ListActiveAsync(CancellationToken ct)
        => (await alerts.ListStatesAsync(ct)).Where(s => s.Level != AlertLevel.Normal).OrderByDescending(s => s.Level).ThenBy(s => s.Since)
            .Select(s => new AlertStateDto(s.RuleKey, s.Resource, s.RootResource, s.RootName, s.Level.ToString(), s.Message, s.Since, s.UpdatedAt)).ToList();

    private static AlertRuleDto ToDto(AlertRule r) => new(r.Key, r.Name, r.Warning, r.Critical, r.ConsecutiveSamples, r.LowerIsWorse, r.Enabled);

    // ---------- Avaliação ----------

    /// <summary>Um ciclo do avaliador (a cada 15 s): lê as fontes, atualiza estados, incidentes e caixa de saída.</summary>
    public async Task<int> EvaluateAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var rules = (await EnsureRulesAsync(ct)).ToDictionary(r => r.Key);
        var states = (await alerts.ListStatesAsync(ct)).ToDictionary(s => s.Key);
        var observations = await ObserveAsync(now, ct);
        var transitions = 0;
        var touched = new HashSet<Guid>();

        foreach (var o in observations)
        {
            if (!rules.TryGetValue(o.Key.RuleKey, out var rule)) continue;
            if (!states.TryGetValue(o.Key, out var state))
            {
                state = AlertState.Create(o.Key, o.RootResource, o.RootName, now);
                await alerts.AddStateAsync(state, ct);
                states[o.Key] = state;
            }
            AlertLevel level;
            if (o.Suppressed) level = AlertLevel.Normal;
            else if (o.Window is not null) level = rule.Evaluate(o.Window);
            else
            {
                if (o.Value is { } v) state.AddSample(v);
                level = o.Value is null ? AlertLevel.Normal : rule.Evaluate(state.Samples);
            }
            var transition = state.Apply(level, o.Message, o.RootName, now);
            if (transition == AlertTransition.None) continue;
            transitions++;
            if (await RouteAsync(state, transition, now, ct) is { } id) touched.Add(id);
        }

        // Container que sumiu do inventário (removido) não é mais observado: o alerta dele volta ao normal (SDD §24, D23).
        var observed = observations.Select(o => o.Key).ToHashSet();
        foreach (var state in states.Values.Where(s => s.RuleKey == AlertRule.Keys.ContainerRestartLoop && s.Level != AlertLevel.Normal
                                                       && !observed.Contains(s.Key)))
        {
            var transition = state.Apply(AlertLevel.Normal, "Container removido do servidor", state.RootName, now);
            if (transition == AlertTransition.None) continue;
            transitions++;
            if (await RouteAsync(state, transition, now, ct) is { } id) touched.Add(id);
        }

        await alerts.SaveChangesAsync(ct);
        foreach (var id in touched) await _notifier.IncidentChangedAsync(id, ct);
        return transitions;
    }

    /// <summary>Leva a transição ao incidente do recurso raiz (RF132, RF134, RF137) e enfileira as notificações.</summary>
    private async Task<Guid?> RouteAsync(AlertState state, AlertTransition transition, DateTimeOffset now, CancellationToken ct)
    {
        var incident = await alerts.GetOpenIncidentAsync(state.RootResource, ct);
        if (incident is null)
        {
            if (state.Level == AlertLevel.Normal) return null;
            incident = Incident.Open(state.RootResource, state.RootName, state.Key, state.Level, state.Message, now);
            await alerts.AddIncidentAsync(incident, ct);
            await EnqueueAsync(incident, NotificationEvent.Opened, now, ct);
            await audit.RecordAsync(new AuditRecord("bim", "alerts", "incident.open", $"incident/{incident.Id}", "Success",
                $"{state.RuleKey} {state.Resource} {state.Level}", now), ct);
            return incident.Id;
        }

        var change = incident.ObserveChange(state.Key, state.Level, state.Message, now);
        if (change == IncidentChange.Escalated) await EnqueueAsync(incident, NotificationEvent.Escalated, now, ct);
        else if (change == IncidentChange.NewCriticalAlert) await EnqueueAsync(incident, NotificationEvent.NewAlert, now, ct, state.Message);
        else if (!incident.IsOpen)
        {
            await EnqueueAsync(incident, NotificationEvent.Resolved, now, ct);
            await audit.RecordAsync(new AuditRecord("bim", "alerts", "incident.resolve", $"incident/{incident.Id}", "Success", "automático", now), ct);
        }
        return incident.Id;
    }

    private async Task<List<AlertObservation>> ObserveAsync(DateTimeOffset now, CancellationToken ct)
    {
        var list = new List<AlertObservation>();
        var serverList = await servers.ListAsync(null, 0, 10_000, ct);
        var serverNames = serverList.ToDictionary(s => s.Id, s => s.Name);

        foreach (var s in serverList.Where(s => s.Agent is { IsRevoked: false } && s.LastHeartbeatAt is not null))
        {
            var root = $"server/{s.Id}";
            var silence = Math.Max(0, (now - s.LastHeartbeatAt!.Value).TotalSeconds);
            list.Add(new(new(AlertRule.Keys.AgentSilence, root), root, s.Name, silence,
                silence < 30 ? "Agente comunicando" : $"Agente sem comunicação há {silence:0} s", Window: [silence], Suppressed: s.InMaintenance));

            var metrics = (await servers.GetRecentMetricsAsync(s.Id, MetricWindow, ct)).OrderBy(m => m.CollectedAt).ToList();
            if (metrics.Count == 0) continue;
            var last = metrics[^1];
            list.Add(new(new(AlertRule.Keys.Cpu, root), root, s.Name, last.CpuPercent, $"CPU em {last.CpuPercent:0} %",
                metrics.Select(m => m.CpuPercent).ToList(), s.InMaintenance));
            list.Add(new(new(AlertRule.Keys.Memory, root), root, s.Name, last.MemoryPercent, $"Memória em {last.MemoryPercent:0} %",
                metrics.Select(m => m.MemoryPercent).ToList(), s.InMaintenance));
            list.Add(new(new(AlertRule.Keys.Disk, root), root, s.Name, last.DiskPercent, $"Disco em {last.DiskPercent:0} %",
                metrics.Select(m => m.DiskPercent).ToList(), s.InMaintenance));
        }

        var policies = await databases.ListPoliciesAsync(null, ct);
        foreach (var db in await databases.ListAsync(null, ct))
        {
            var root = $"server/{db.ServerId}";
            var rootName = serverNames.GetValueOrDefault(db.ServerId, "Servidor");
            var maintenance = serverList.FirstOrDefault(s => s.Id == db.ServerId)?.InMaintenance ?? false;
            if (db.IsExpress)
            {
                var usage = db.ExpressLimit.UsagePercent;
                list.Add(new(new(AlertRule.Keys.SqlExpress, $"database/{db.Id}"), root, rootName, usage,
                    $"Banco {db.Name} em {usage:0} % do limite do Express", Window: [usage], Suppressed: maintenance));
            }
            // SDD §25 (D27/D28): AUTO_CLOSE e bloqueios.
            if (db.AutoClose is { } autoClose)
                list.Add(new(new(AlertRule.Keys.SqlAutoClose, $"database/{db.Id}/auto-close"), root, rootName, autoClose ? 1 : 0,
                    autoClose ? $"Banco {db.Name} com AUTO_CLOSE ligado (lento e esconde o uso do log)" : $"AUTO_CLOSE de {db.Name} desligado",
                    Window: [autoClose ? 1 : 0], Suppressed: maintenance));
            if (db.LongestBlockSeconds is { } block)
                list.Add(new(new(AlertRule.Keys.SqlBlocking, $"database/{db.Id}/blocking"), root, rootName, block,
                    block == 0 ? $"Sem bloqueios em {db.Name}"
                        : $"{db.BlockedSessions ?? 0} sessão(ões) bloqueada(s) em {db.Name}, a maior há {block} s",
                    Window: [block], Suppressed: maintenance));

            var recent = await databases.ListBackupsAsync(db.Id, 20, ct);
            // D66: só conta falha de banco que o BIM protege (chave ligada, ou já teve backup verificado do BIM).
            var protectedByBim = policies.Any(p => p.ServerId == db.ServerId && p.AutomaticEnabled
                    && string.Equals(p.DatabaseName, db.Name, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.InstanceName, db.InstanceName, StringComparison.OrdinalIgnoreCase))
                || recent.Any(b => b.Status == BackupRecordStatus.Verified);
            var failures = protectedByBim ? recent.OrderByDescending(b => b.FinishedAt).TakeWhile(b => b.Status != BackupRecordStatus.Verified).Count() : 0;
            if (recent.Count > 0)
                list.Add(new(new(AlertRule.Keys.BackupFailure, $"database/{db.Id}"), root, rootName, failures,
                    !protectedByBim ? $"BIM não faz backup de {db.Name}"
                        : failures == 0 ? $"Backups de {db.Name} normais" : $"{failures} backup(s) seguidos de {db.Name} com falha", Window: [failures],
                    Suppressed: maintenance));

            // RF077: teste de restauração com falha é crítico na primeira vez (SDD §19.3).
            var agentId = serverList.FirstOrDefault(s => s.Id == db.ServerId)?.Agent?.Id;
            if (commands is not null && agentId is { } aid)
            {
                var tests = (await commands.ListByTypeAsync(aid, AgentCommandType.RestoreTest, $"database/{db.Name}", 10, ct))
                    .Where(c => c.IsFinished && c.Status != AgentCommandStatus.Cancelled).ToList();
                if (tests.Count > 0)
                {
                    var failed = tests.TakeWhile(c => c.Status != AgentCommandStatus.Succeeded).Count();
                    list.Add(new(new(AlertRule.Keys.RestoreTestFailed, $"database/{db.Id}/restore-test"), root, rootName, failed,
                        failed == 0 ? $"Último teste de restauração de {db.Name} passou"
                            : $"Teste de restauração de {db.Name} falhou ({failed} seguido(s)): {tests[0].ErrorMessage}",
                        Window: [failed], Suppressed: maintenance));
                }
            }
        }

        // Loop de reinício (SDD §24, D23): incidente no servidor do container.
        if (docker is not null)
        {
            foreach (var c in (await docker.ListAsync(null, ct)).Where(c => c.RestartCount is not null || c.State == Domain.Docker.ContainerState.Restarting))
            {
                var root = $"server/{c.ServerId}";
                var restarts = c.State == Domain.Docker.ContainerState.Restarting
                    ? Math.Max(c.RestartsInWindow, Domain.Docker.DockerContainer.RestartLoopThreshold) : c.RestartsInWindow;
                var maintenance = serverList.FirstOrDefault(s => s.Id == c.ServerId)?.InMaintenance ?? false;
                list.Add(new(new(AlertRule.Keys.ContainerRestartLoop, $"{root}/container/{c.ContainerId[..12]}"), root,
                    serverNames.GetValueOrDefault(c.ServerId, "Servidor"), restarts,
                    restarts == 0 ? $"Container {c.Name} estável" : $"Container {c.Name} com {restarts} reinício(s) em 10 min ({c.StatusText})",
                    Window: [restarts], Suppressed: maintenance));
            }
        }

        foreach (var g in await sync.ListGroupsAsync(ct))
        {
            var root = $"sync-group/{g.Id}";
            if (g.IsPaused) { list.Add(new(new(AlertRule.Keys.SyncLag, root), root, g.Name, null, "Grupo pausado", Suppressed: true)); continue; }
            list.Add(new(new(AlertRule.Keys.SyncLag, root), root, g.Name, g.MaxLagSeconds,
                g.MaxLagSeconds is { } lag ? $"Atraso de sincronização de {lag} s" : "Atraso desconhecido"));
        }

        foreach (var app in await apps.ListAsync(ct))
        {
            var root = $"application/{app.Id}";
            var inMaintenance = app.InMaintenance(now);
            foreach (var (endpoint, status) in await applications.EndpointStatusesAsync(app, ct))
            {
                if (status.LastCheckAt is null) continue;
                var failures = status.ConsecutiveFailures;
                list.Add(new(new(AlertRule.Keys.HealthFailures, $"{root}/endpoint/{endpoint.Id}"), root, app.Name, failures,
                    failures == 0 ? $"{endpoint.Kind} respondendo" : $"{endpoint.Kind} com {failures} falha(s) seguidas: {status.LastError}",
                    Window: [failures], Suppressed: inMaintenance || endpoint.Kind == EndpointKind.Dependencies));
                if (status.CertificateExpiresAt is { } expires)
                {
                    var days = Math.Floor((expires - now).TotalDays);
                    var host = new Uri(endpoint.Url).Host;
                    list.Add(new(new(AlertRule.Keys.SslExpiry, $"{root}/certificate/{host}"), root, app.Name, days,
                        $"Certificado de {host} vence em {days:0} dia(s)", Window: [days], Suppressed: inMaintenance));
                }
            }
        }
        // Cópia externa no Acronis (SDD §28).
        if (acronis is not null) list.AddRange(await Acronis.AcronisService.ObserveAsync(acronis, serverList, now, ct));
        return list;
    }

    // ---------- Incidentes ----------

    public async Task<IReadOnlyList<IncidentDto>> ListIncidentsAsync(bool? open, int take, CancellationToken ct)
        => (await alerts.ListIncidentsAsync(open, null, Math.Clamp(take, 1, 500), ct)).Select(ToDto).ToList();

    public async Task<IncidentDto?> GetIncidentAsync(Guid id, CancellationToken ct)
        => await alerts.GetIncidentAsync(id, ct) is { } i ? ToDto(i) : null;

    public async Task<string> ReportAsync(Guid id, CancellationToken ct)
        => (await alerts.GetIncidentAsync(id, ct) ?? throw new NotFoundException("Incidente não encontrado.")).ToMarkdownReport();

    public async Task<IncidentMetricsDto> MetricsAsync(int days, CancellationToken ct)
    {
        var d = Math.Clamp(days, 1, 365);
        var m = IncidentMetrics.From(await alerts.ListIncidentsAsync(null, clock.UtcNow.AddDays(-d), 10_000, ct));
        return new IncidentMetricsDto(d, m.Total, m.Open, (int?)m.MeanTimeToAcknowledge?.TotalSeconds, (int?)m.MeanTimeToResolve?.TotalSeconds);
    }

    public Task<IncidentDto> AcknowledgeAsync(Guid id, Actor actor, CancellationToken ct)
        => ChangeAsync(id, actor, "incident.acknowledge", null, (i, now) => i.Acknowledge(actor.Name, now), ct);

    public Task<IncidentDto> AssignAsync(Guid id, string assignee, Actor actor, CancellationToken ct)
        => ChangeAsync(id, actor, "incident.assign", $"responsável={assignee}", (i, now) => i.Assign(assignee, actor.Name, now), ct);

    public Task<IncidentDto> AddNoteAsync(Guid id, string text, Actor actor, CancellationToken ct)
        => ChangeAsync(id, actor, "incident.note", null, (i, now) => i.AddNote(text, actor.Name, now), ct);

    public async Task<IncidentDto> ResolveAsync(Guid id, string rootCause, Actor actor, CancellationToken ct)
    {
        var result = await ChangeAsync(id, actor, "incident.resolve", $"causa={rootCause}", (i, now) =>
        {
            if (i.IsOpen) i.Resolve(rootCause, actor.Name, now); else i.SetRootCause(rootCause, actor.Name, now);
        }, ct);
        return result;
    }

    private async Task<IncidentDto> ChangeAsync(Guid id, Actor actor, string action, string? details, Action<Incident, DateTimeOffset> change, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var incident = await alerts.GetIncidentAsync(id, ct) ?? throw new NotFoundException("Incidente não encontrado.");
        var wasOpen = incident.IsOpen;
        change(incident, now);
        if (wasOpen && !incident.IsOpen)
        {
            // Encerramento manual: zera os estados para o próximo problema abrir um incidente novo.
            foreach (var s in (await alerts.ListStatesAsync(ct)).Where(s => s.RootResource == incident.RootResource && s.Level != AlertLevel.Normal))
                s.Apply(AlertLevel.Normal, s.Message, s.RootName, now);
            await EnqueueAsync(incident, NotificationEvent.Resolved, now, ct);
        }
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, action, $"incident/{incident.Id}", "Success", details, now), ct);
        await alerts.SaveChangesAsync(ct);
        await _notifier.IncidentChangedAsync(incident.Id, ct);
        return ToDto(incident);
    }

    private static IncidentDto ToDto(Incident i) => new(i.Id, i.Number, i.Title, i.RootResource, i.RootName, i.Status.ToString(), i.Severity.ToString(),
        i.Assignee, i.RootCause, i.AutoResolved, i.OpenedAt, i.AcknowledgedAt, i.ResolvedAt,
        i.Alerts.Select(a => new IncidentAlertDto(a.RuleKey, a.Resource, a.Level.ToString(), a.PeakLevel.ToString(), a.Message, a.RaisedAt, a.UpdatedAt)).ToList(),
        i.Timeline.Select(e => new IncidentEventDto(e.At, e.Kind, e.Actor, e.Text)).ToList());

    // ---------- Notificações ----------

    public async Task<IReadOnlyList<NotificationChannelDto>> ListChannelsAsync(CancellationToken ct)
    {
        var channels = await alerts.ListChannelsAsync(ct);
        return Enum.GetValues<NotificationChannelKind>().Select(k => channels.FirstOrDefault(c => c.Kind == k) is { } c
            ? new NotificationChannelDto(k.ToString(), c.Enabled, c.Settings, c.ProtectedSecret is not null, c.LastSentAt, c.LastError)
            : new NotificationChannelDto(k.ToString(), false, new Dictionary<string, string>(), false, null, null)).ToList();
    }

    public async Task<NotificationChannelDto> SaveChannelAsync(string kind, SaveNotificationChannelRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var k = ParseKind(kind);
        var channel = (await alerts.ListChannelsAsync(ct)).FirstOrDefault(c => c.Kind == k);
        if (channel is null) await alerts.AddChannelAsync(channel = NotificationChannel.Create(k, now), ct);
        var secret = req.Secret is null ? null : req.Secret.Length == 0 ? "" : secrets.Protect(req.Secret);
        channel.Configure(req.Enabled, req.Settings ?? new Dictionary<string, string>(), secret, now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "notification.channel.update", $"notification-channel/{k}", "Success",
            $"ativo={channel.Enabled} campos={string.Join(',', channel.Settings.Keys)} segredo={(req.Secret is null ? "mantido" : "alterado")}", now), ct);
        await alerts.SaveChangesAsync(ct);
        return (await ListChannelsAsync(ct)).Single(c => c.Kind == k.ToString());
    }

    /// <summary>Envia uma mensagem de teste na hora (sem caixa de saída) e devolve o erro, se houver.</summary>
    public async Task<string?> TestChannelAsync(string kind, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var k = ParseKind(kind);
        var channel = (await alerts.ListChannelsAsync(ct)).FirstOrDefault(c => c.Kind == k) ?? throw new ConflictException("Configure o canal antes de testar.");
        var message = new OutgoingNotification(NotificationEvent.Test, "[BIM] Teste de notificação", $"Mensagem de teste enviada por {actor.Name}.",
            JsonSerializer.Serialize(new { @event = "test", sentBy = actor.Name, at = now }, Json));
        string? error = null;
        try { await Sender(k).SendAsync(channel.Settings, Secret(channel), message, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { error = ex.Message; }
        channel.RecordResult(error is null, error, now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "notification.test", $"notification-channel/{k}", error is null ? "Success" : "Failed", error, now), ct);
        await alerts.SaveChangesAsync(ct);
        return error;
    }

    public async Task<IReadOnlyList<NotificationDeliveryDto>> ListDeliveriesAsync(int take, CancellationToken ct)
        => (await alerts.ListDeliveriesAsync(Math.Clamp(take, 1, 500), ct)).Select(d => new NotificationDeliveryDto(d.Id, d.Channel.ToString(), d.Event.ToString(),
            d.Subject, d.Status.ToString(), d.Attempts, d.CreatedAt, d.SentAt, d.LastError)).ToList();

    /// <summary>Envia o que está vencido na caixa de saída. Um canal com erro não segura os outros.</summary>
    public async Task<int> DispatchAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var channels = (await alerts.ListChannelsAsync(ct)).ToDictionary(c => c.Kind);
        var sent = 0;
        foreach (var d in await alerts.ListDueDeliveriesAsync(now, 50, ct))
        {
            if (!channels.TryGetValue(d.Channel, out var channel) || !channel.Enabled) { d.Failed("Canal desativado.", now); continue; }
            try
            {
                await Sender(d.Channel).SendAsync(channel.Settings, Secret(channel), new OutgoingNotification(d.Event, d.Subject, d.Body, d.Payload), ct);
                d.Succeeded(now);
                channel.RecordResult(true, null, now);
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                d.Failed(ex.Message, now);
                channel.RecordResult(false, ex.Message, now);
            }
        }
        await alerts.SaveChangesAsync(ct);
        return sent;
    }

    private async Task EnqueueAsync(Incident incident, NotificationEvent ev, DateTimeOffset now, CancellationToken ct, string? newAlert = null)
    {
        var message = Compose(incident, ev, now, newAlert);
        foreach (var c in (await alerts.ListChannelsAsync(ct)).Where(c => c.Enabled))
            await alerts.AddDeliveryAsync(NotificationDelivery.Create(incident.Id, c.Kind, ev, message.Subject, message.Body, message.Payload, now), ct);
    }

    public static OutgoingNotification Compose(Incident incident, NotificationEvent ev, DateTimeOffset now, string? newAlert = null)
    {
        var label = ev switch
        {
            NotificationEvent.Resolved => "Resolvido",
            NotificationEvent.Escalated => $"Agravado para {Incident.Label(incident.Severity)}",
            _ => Incident.Label(incident.Severity)
        };
        // D65: o alerta novo vai no assunto, senão ele some atrás do título antigo do incidente.
        var subject = ev == NotificationEvent.NewAlert && newAlert is not null
            ? $"[BIM] Novo alerta crítico em {incident.RootName}: {newAlert}"
            : $"[BIM] {label}: {incident.Title}";
        var active = incident.Alerts.Where(a => a.Active).Select(a => $"- {Incident.Label(a.Level)}: {a.Message}").ToList();
        var duration = (incident.ResolvedAt ?? now) - incident.OpenedAt;
        var body = ev == NotificationEvent.Resolved
            ? $"Incidente #{incident.Number} resolvido{(incident.AutoResolved ? " automaticamente" : "")} depois de {Math.Max(1, (int)duration.TotalMinutes)} min.\n{incident.RootName}"
                + (incident.RootCause is { } rc ? $"\nCausa raiz: {rc}" : "")
            : (ev == NotificationEvent.NewAlert && newAlert is not null ? $"Novo alerta crítico: {newAlert}\n" : "")
              + $"Incidente #{incident.Number} em {incident.RootName}.\n{string.Join('\n', active)}";
        var payload = JsonSerializer.Serialize(new
        {
            @event = ev.ToString().ToLowerInvariant(), incident = incident.Id, number = incident.Number, title = incident.Title,
            severity = incident.Severity.ToString(), status = incident.Status.ToString(), resource = incident.RootResource,
            openedAt = incident.OpenedAt, resolvedAt = incident.ResolvedAt,
            alerts = incident.Alerts.Select(a => new { rule = a.RuleKey, resource = a.Resource, level = a.Level.ToString(), message = a.Message }),
        }, Json);
        return new OutgoingNotification(ev, subject, body, payload);
    }

    private INotificationSender Sender(NotificationChannelKind kind)
        => senders.FirstOrDefault(s => s.Kind == kind) ?? throw new InvalidOperationException($"Sem implementação para {kind}.");

    private string? Secret(NotificationChannel c) => c.ProtectedSecret is null ? null : secrets.Unprotect(c.ProtectedSecret);

    private static NotificationChannelKind ParseKind(string kind)
        => Enum.TryParse<NotificationChannelKind>(kind, true, out var k) ? k : throw new NotFoundException($"Canal desconhecido: {kind}.");
}
