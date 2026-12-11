using Bonomi.BIM.Application.Retention;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Monitoring;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Application.Sync;
using Bonomi.BIM.Contracts.Monitoring;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Alerts;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.UnitTests.Application;

[Trait("Module", "MOD-09")]
public class ApplicationServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Actor Ops = new("ops@bonomi", "10.0.0.9");
    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryApplicationRepository _repo = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly FakeHealthProbe _probe;
    private readonly ApplicationService _sut;
    private readonly Dictionary<Guid, DateTimeOffset> _lastRun = new();

    public ApplicationServiceTests()
    {
        _probe = new FakeHealthProbe(_clock);
        _sut = new ApplicationService(_repo, _audit, _clock);
    }

    internal static SaveApplicationRequest Fiado(int interval = 15) => new("Fiado Digital API", Guid.NewGuid(), "API", null, ["LabDb"],
        [new HealthEndpointRequest("Live", "https://api.fiado.app/health/live", IntervalSeconds: interval),
         new HealthEndpointRequest("Ready", "https://api.fiado.app/health/ready", IntervalSeconds: interval)]);

    private async Task TickAsync(int seconds = 15)
    {
        await _sut.RunDueChecksAsync(_probe, _lastRun, default);
        _clock.UtcNow = _clock.UtcNow.AddSeconds(seconds);
    }

    [Fact, Trait("Req", "RF115"), Trait("Req", "RF116")]
    public async Task Creates_application_with_endpoints_and_audits()
    {
        var app = await _sut.CreateAsync(Fiado(), Ops, default);
        Assert.Equal(2, app.Endpoints.Count);
        Assert.Equal("Unknown", app.Health);
        Assert.Contains(_audit.Entries, e => e.Action == "application.create");
        await Assert.ThrowsAsync<DomainException>(() => _sut.CreateAsync(Fiado() with { Endpoints = [new HealthEndpointRequest("Bogus", "https://x/h")] }, Ops, default));
    }

    [Fact, Trait("Req", "RF117"), Trait("Req", "RF118")]
    public async Task Checks_each_endpoint_on_its_interval_and_reports_status()
    {
        var app = await _sut.CreateAsync(Fiado(), Ops, default);
        await _sut.RunDueChecksAsync(_probe, _lastRun, default);
        await _sut.RunDueChecksAsync(_probe, _lastRun, default); // ainda dentro do intervalo
        Assert.Equal(2, _probe.Calls);

        var dto = (await _sut.GetAsync(app.Id, default))!;
        Assert.Equal("Healthy", dto.Health);
        Assert.All(dto.Endpoints, e => Assert.Equal(40, e.LastDurationMs));
    }

    [Fact, Trait("Req", "Sec23")]
    public async Task Round_reports_failures_and_state_changes_so_alerts_can_be_evaluated_at_once()
    {
        await _sut.CreateAsync(Fiado(), Ops, default);
        var first = await _sut.RunDueChecksAsync(_probe, _lastRun, default);
        Assert.Equal(new HealthCheckRound(2, 0, 1), first); // Unknown -> Healthy
        _clock.UtcNow = _clock.UtcNow.AddSeconds(15);
        Assert.Equal(new HealthCheckRound(2, 0, 0), await _sut.RunDueChecksAsync(_probe, _lastRun, default));
        _clock.UtcNow = _clock.UtcNow.AddSeconds(15);
        _probe.Up = false;
        var failing = await _sut.RunDueChecksAsync(_probe, _lastRun, default);
        Assert.Equal(2, failing.Failed);
        Assert.True(failing.NeedsEvaluation);
        Assert.False(new HealthCheckRound(2, 0, 0).NeedsEvaluation);
    }

    [Fact, Trait("Req", "RF121"), Trait("Req", "RF124")]
    public async Task Failures_turn_into_down_outage_and_lower_availability()
    {
        var app = await _sut.CreateAsync(Fiado(), Ops, default);
        for (var i = 0; i < 4; i++) await TickAsync();
        _probe.Up = false;
        for (var i = 0; i < 4; i++) await TickAsync();

        var dto = (await _sut.GetAsync(app.Id, default))!;
        Assert.Equal("Down", dto.Health);
        Assert.All(dto.Endpoints, e => Assert.Equal(4, e.ConsecutiveFailures));
        var outages = await _sut.ListOutagesAsync(app.Id, default);
        Assert.Equal(2, outages.Count);
        Assert.All(outages, o => Assert.Null(o.EndedAt));
        var availability = await _sut.AvailabilityAsync(app.Id, 1, default);
        Assert.Equal(50, availability.Percent!.Value, 0);
    }

    [Fact, Trait("Req", "RF123")]
    public async Task Maintenance_shows_and_ends()
    {
        var app = await _sut.CreateAsync(Fiado(), Ops, default);
        var dto = await _sut.ScheduleMaintenanceAsync(app.Id, new ScheduleMaintenanceRequest(Now, Now.AddHours(1), "deploy"), Ops, default);
        Assert.Equal("Maintenance", dto.Health);
        dto = await _sut.EndMaintenanceAsync(app.Id, dto.Maintenance.Single().Id, Ops, default);
        Assert.Empty(dto.Maintenance);
    }

    [Fact]
    public async Task Old_results_are_purged_after_seven_days()
    {
        var app = await _sut.CreateAsync(Fiado(), Ops, default);
        await TickAsync();
        _clock.UtcNow = Now.AddDays(8);
        Assert.Equal(2, await _sut.PurgeAsync(default));
    }

    [Fact, Trait("Req", "RF124")]
    public async Task Retention_is_configurable()
    {
        var sut = new ApplicationService(_repo, _audit, _clock, retention: new RetentionOptions { HealthCheckDays = 30 });
        var app = await sut.CreateAsync(Fiado(), Ops, default);
        await sut.RunDueChecksAsync(_probe, _lastRun, default);
        _clock.UtcNow = Now.AddDays(20);

        Assert.Equal(0, await sut.PurgeAsync(default));
        Assert.Equal(2, (await sut.ListChecksAsync(app.Id, null, 100, default)).Count);
        Assert.Equal(30, sut.Settings.HealthCheckRetentionDays);
        _clock.UtcNow = Now.AddDays(31);
        Assert.Equal(2, await sut.PurgeAsync(default));
    }
}

[Trait("Module", "MOD-10")]
public class AlertServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Actor Ops = new("ops@bonomi", "10.0.0.9");
    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _servers = new();
    private readonly InMemoryDatabaseRepository _dbs = new();
    private readonly InMemorySyncRepository _sync = new();
    private readonly InMemoryAgentCommandRepository _commands = new();
    private readonly InMemoryApplicationRepository _apps = new();
    private readonly InMemoryAlertRepository _alerts = new();
    private readonly InMemoryAcronisRepository _acronis = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly RecordingSender _webhook = new(NotificationChannelKind.Webhook);
    private readonly RecordingSender _telegram = new(NotificationChannelKind.Telegram);
    private readonly ApplicationService _applications;
    private readonly FakeHealthProbe _probe;
    private AlertService _sut;
    private Server _server = null!;

    public AlertServiceTests()
    {
        _applications = new ApplicationService(_apps, _audit, _clock);
        _probe = new FakeHealthProbe(_clock);
        _sut = NewService();
    }

    private AlertService NewService() => new(_alerts, _servers, _dbs, _apps, new SyncService(_servers, _dbs, _sync, _commands, _audit, _clock),
        _applications, [_webhook, _telegram], new FakeSecretProtector(), _audit, _clock, _notifier, _commands, _docker, _acronis);

    private readonly InMemoryDockerRepository _docker = new();

    private async Task ServerAsync()
    {
        var svc = new ServerService(_servers, _audit, _clock, new FakeCertificateAuthority(), _commands);
        var reg = await svc.RegisterAsync(new CreateServerRequest("SQL-01", null, "10.8.0.11", null, Guid.NewGuid(), null, null, null), Ops, default);
        await svc.EnrollAgentAsync(new Bonomi.BIM.Contracts.Agents.EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.7.0", "CSR"), "ip", default);
        _server = _servers.Servers.Single();
        _server.RecordHeartbeat(Heartbeat.Empty, _clock.UtcNow);
    }

    private async Task ChannelsAsync()
    {
        await _sut.SaveChannelAsync("webhook", new SaveNotificationChannelRequest(true, new Dictionary<string, string> { ["url"] = "https://hooks.example/bim" }, "s3gredo"), Ops, default);
        await _sut.SaveChannelAsync("telegram", new SaveNotificationChannelRequest(true, new Dictionary<string, string> { ["chatId"] = "-100123" }, "bot:token"), Ops, default);
    }

    private void Metrics(double cpu, double mem = 40, double disk = 50, int count = 4)
    {
        for (var i = 0; i < count; i++)
            _servers.Metrics.Add(new ServerMetricSample(Guid.NewGuid(), _server.Id, _clock.UtcNow.AddSeconds(-10 * (count - i)), cpu, mem, disk, 0, 0));
    }

    private async Task StepAsync(int seconds = 15)
    {
        _clock.UtcNow = _clock.UtcNow.AddSeconds(seconds);
        _server.RecordHeartbeat(Heartbeat.Empty, _clock.UtcNow);
        await _sut.EvaluateAsync(default);
    }

    [Fact, Trait("Req", "RF126")]
    public async Task Default_rules_are_created_and_editable_with_audit()
    {
        var rules = await _sut.ListRulesAsync(default);
        Assert.Equal(16, rules.Count);
        var updated = await _sut.UpdateRuleAsync("cpu.sustained", new UpdateAlertRuleRequest(70, 85, 3, true), Ops, default);
        Assert.Equal(70, updated.Warning);
        Assert.Contains(_audit.Entries, e => e.Action == "alert.rule.update" && e.Details!.Contains("antes=75/90/4"));
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.UpdateRuleAsync("nope", new UpdateAlertRuleRequest(1, 2, 1, true), Ops, default));
    }

    [Fact, Trait("Req", "RF134"), Trait("Req", "RF133"), Trait("Req", "RF128")]
    public async Task Sustained_cpu_opens_one_incident_and_notifies_each_channel_once()
    {
        await ServerAsync();
        await ChannelsAsync();
        Metrics(cpu: 95);
        await StepAsync();
        await StepAsync();
        _sut = NewService(); // API reiniciada
        await StepAsync();

        var incident = Assert.Single(_alerts.Incidents);
        Assert.Equal(AlertLevel.Critical, incident.Severity);
        Assert.Equal(1, incident.Number);
        Assert.Equal(2, _alerts.Deliveries.Count);
        Assert.All(_alerts.Deliveries, d => Assert.Equal(NotificationEvent.Opened, d.Event));
        Assert.Contains("[BIM] Crítico: SQL-01: CPU em 95 %", _alerts.Deliveries[0].Subject);
        Assert.Contains($"incident:{incident.Id}", _notifier.Events);
        Assert.Contains(_audit.Entries, e => e.Action == "incident.open");
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Stale_acronis_backup_opens_incident_on_linked_server_and_closes_after_success()
    {
        await ServerAsync();
        await ChannelsAsync();
        var client = new FakeAcronisClient();
        var acronis = new Bonomi.BIM.Application.Acronis.AcronisService(_acronis, client, _servers, new FakeSecretProtector(), _audit, _clock);
        await acronis.SaveAsync(new Bonomi.BIM.Contracts.Acronis.SaveAcronisIntegrationRequest(true, "https://br01-cloud.acronis.com", "c", null, "s"), Ops, default);
        Bonomi.BIM.Domain.Acronis.AcronisResourceStatus Machine(double hours) => new("m1", "sql-01.bonomi.local", "ok", "Diário",
            [new("policy.backup.machine", _clock.UtcNow.AddHours(-hours), _clock.UtcNow.AddHours(-hours), null)]);
        client.Machines.Add(Machine(52));
        await acronis.SyncAsync(default);
        await _sut.EvaluateAsync(default);

        var incident = Assert.Single(_alerts.Incidents);
        Assert.Equal($"server/{_server.Id}", incident.RootResource);
        Assert.Equal(AlertLevel.Critical, incident.Severity);
        Assert.Contains("último backup de sql-01.bonomi.local com sucesso há 52 h", incident.Alerts.Single().Message);

        client.Machines[0] = Machine(1);
        await acronis.SyncAsync(default);
        await _sut.EvaluateAsync(default);
        Assert.Equal(IncidentStatus.Resolved, Assert.Single(_alerts.Incidents).Status);
    }

    [Fact, Trait("Req", "RF132"), Trait("Req", "RF137")]
    public async Task Related_alerts_share_the_incident_and_recovery_is_notified()
    {
        await ServerAsync();
        await ChannelsAsync();
        Metrics(cpu: 80, disk: 80);
        await StepAsync();
        Assert.Single(_alerts.Incidents);
        Assert.Equal(2, _alerts.Incidents[0].Alerts.Count);

        _clock.UtcNow = _clock.UtcNow.AddSeconds(60); // amostras novas, mais recentes que as anteriores
        Metrics(cpu: 92, disk: 80);
        await StepAsync();
        Assert.Contains(_alerts.Deliveries, d => d.Event == NotificationEvent.Escalated);

        _clock.UtcNow = _clock.UtcNow.AddSeconds(60);
        Metrics(cpu: 20, disk: 40);
        await StepAsync();
        var incident = Assert.Single(_alerts.Incidents);
        Assert.Equal(IncidentStatus.Resolved, incident.Status);
        Assert.True(incident.AutoResolved);
        Assert.Equal(2, _alerts.Deliveries.Count(d => d.Event == NotificationEvent.Resolved));
    }

    [Fact, Trait("Req", "RF054"), Trait("Req", "RF055")]
    public async Task Auto_close_warns_and_long_blocking_is_critical_on_the_server_incident()
    {
        await ServerAsync();
        var agent = _server.Agent!;
        var dbService = new DatabaseService(_servers, _dbs, _commands, _audit, _clock);
        await dbService.ReportDatabasesAsync(agent.Id, agent.CertificateThumbprint!, [
            new Bonomi.BIM.Contracts.Agents.DatabaseReport("SQLEXPRESS", "16.0", "Express", 4, "LabDb", "ONLINE", "FULL", 1, 1, 1, 3,
                AutoClose: true, AutoShrink: false, PageVerify: "CHECKSUM", BlockedSessions: 2, LongestBlockSeconds: 150)], default);
        await StepAsync();

        var incident = Assert.Single(_alerts.Incidents);
        Assert.Equal(AlertLevel.Critical, incident.Severity);
        Assert.Contains(_alerts.States, s => s.RuleKey == "sqlserver.auto-close" && s.Level == AlertLevel.Warning && s.Message.Contains("AUTO_CLOSE"));
        Assert.Contains(_alerts.States, s => s.RuleKey == "sqlserver.blocking" && s.Level == AlertLevel.Critical && s.Message.Contains("150 s"));
    }

    [Fact, Trait("Req", "RF042")]
    public async Task Container_in_restart_loop_opens_an_incident_on_its_server_and_clears()
    {
        await ServerAsync();
        Bonomi.BIM.Domain.Docker.ContainerSnapshot Snap(int restarts) => new(new string('c', 64), "crashloop", "busybox", "running", "Up 1 second",
            _clock.UtcNow, 0, 0, new Bonomi.BIM.Domain.Docker.ContainerDetails(restarts, "always", null, null, null, null, null, null, null));
        _docker.Containers.AddRange(Bonomi.BIM.Domain.Docker.DockerInventory.Reconcile(_server.Id, [], [Snap(0)], _clock.UtcNow).Added);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(2);
        Bonomi.BIM.Domain.Docker.DockerInventory.Reconcile(_server.Id, _docker.Containers, [Snap(5)], _clock.UtcNow);
        await StepAsync();

        var incident = Assert.Single(_alerts.Incidents);
        Assert.Equal($"server/{_server.Id}", incident.RootResource);
        Assert.Equal(AlertLevel.Critical, incident.Severity);
        Assert.Contains(_alerts.States, s => s.RuleKey == "container.restart-loop" && s.Message.Contains("crashloop") && s.Message.Contains("5 reinício"));

        _clock.UtcNow = _clock.UtcNow.AddMinutes(11);
        Bonomi.BIM.Domain.Docker.DockerInventory.Reconcile(_server.Id, _docker.Containers, [Snap(5)], _clock.UtcNow);
        await StepAsync();
        Assert.False(_alerts.Incidents.Single().IsOpen);
    }

    [Fact, Trait("Req", "RF042")]
    public async Task Removed_container_closes_its_restart_loop_alert()
    {
        await ServerAsync();
        var snap = new Bonomi.BIM.Domain.Docker.ContainerSnapshot(new string('d', 64), "crashloop", "busybox", "restarting", "Restarting (1)",
            _clock.UtcNow, 0, 0, new Bonomi.BIM.Domain.Docker.ContainerDetails(9, "always", null, null, null, null, null, null, null));
        _docker.Containers.AddRange(Bonomi.BIM.Domain.Docker.DockerInventory.Reconcile(_server.Id, [], [snap], _clock.UtcNow).Added);
        await StepAsync();
        Assert.True(Assert.Single(_alerts.Incidents).IsOpen);

        _docker.Containers.Clear(); // docker rm: some do inventário
        await StepAsync();

        Assert.False(_alerts.Incidents.Single().IsOpen);
        Assert.Contains(_alerts.States, s => s.RuleKey == "container.restart-loop" && s.Message.Contains("removido"));
    }

    [Fact]
    public async Task Silent_agent_is_critical_after_sixty_seconds()
    {
        await ServerAsync();
        _clock.UtcNow = Now.AddSeconds(70);
        await _sut.EvaluateAsync(default);
        var state = Assert.Single(_alerts.States, s => s.RuleKey == "agent.silence");
        Assert.Equal(AlertLevel.Critical, state.Level);
        Assert.Contains("70 s", state.Message);
    }

    [Fact, Trait("Req", "RF054"), Trait("Req", "RF132")]
    public async Task Agent_going_silent_inside_an_open_critical_incident_is_notified() // SDD §33, D65 (produção 11/12)
    {
        await ServerAsync();
        await ChannelsAsync();
        Metrics(cpu: 95);
        await StepAsync();
        var incident = Assert.Single(_alerts.Incidents);
        Assert.Equal(AlertLevel.Critical, incident.Severity);
        _alerts.Deliveries.Clear();

        // O agente para de falar: sem heartbeat por 70 s.
        _clock.UtcNow = _clock.UtcNow.AddSeconds(70);
        await _sut.EvaluateAsync(default);
        Assert.Single(_alerts.Incidents);
        Assert.Equal(2, _alerts.Deliveries.Count);
        Assert.All(_alerts.Deliveries, d => Assert.Equal(NotificationEvent.NewAlert, d.Event));
        Assert.Contains("Agente sem comunicação", _alerts.Deliveries[0].Subject);
        Assert.Contains("SQL-01", _alerts.Deliveries[0].Subject);

        // Continua calado: não repete.
        _clock.UtcNow = _clock.UtcNow.AddSeconds(30);
        await _sut.EvaluateAsync(default);
        Assert.Equal(2, _alerts.Deliveries.Count);
    }

    private async Task<Bonomi.BIM.Domain.Databases.SqlDatabase> DatabaseAsync(string name)
    {
        await new Bonomi.BIM.Application.Databases.DatabaseService(_servers, _dbs, _commands, _audit, _clock).ReportDatabasesAsync(
            _server.Agent!.Id, _server.Agent.CertificateThumbprint!, [new("MSSQLSERVER", "16.0", "Standard", 2, name, "ONLINE", "FULL", 1, 1, 1, 0)], default);
        return _dbs.Databases.Single(d => d.Name == name);
    }

    private void FailedBackups(Guid databaseId, int count)
    {
        for (var i = 0; i < count; i++)
            _dbs.Backups.Add(Bonomi.BIM.Domain.Replication.BackupRecord.Failed(databaseId, _server.Id, Bonomi.BIM.Domain.Replication.BackupType.Full,
                "xp_create_subdir negado", null, _clock.UtcNow.AddMinutes(-30 + i)));
    }

    [Fact, Trait("Req", "RF063")]
    public async Task Backup_failures_of_a_database_the_bim_does_not_protect_do_not_keep_an_incident_open() // SDD §33, D66
    {
        await ServerAsync();
        var outside = await DatabaseAsync("Transparencia");
        FailedBackups(outside.Id, 3);
        await StepAsync();
        Assert.DoesNotContain(_alerts.States, s => s.RuleKey == "backup.failure" && s.Level != AlertLevel.Normal);
        Assert.DoesNotContain(_alerts.Incidents, i => i.IsOpen);
    }

    [Fact, Trait("Req", "RF063")]
    public async Task Backup_failures_of_a_protected_database_still_alert()
    {
        await ServerAsync();
        var fiado = await DatabaseAsync("FiadoDigital");
        _dbs.Policies.Add(Bonomi.BIM.Domain.Databases.BackupPolicySettings.Create(_server.Id, "MSSQLSERVER", "FiadoDigital",
            Bonomi.BIM.Domain.Databases.BackupPolicyValues.Default with { AutomaticEnabled = true }, "ops", _clock.UtcNow));
        FailedBackups(fiado.Id, 3);
        await StepAsync();
        Assert.Equal(AlertLevel.Critical, Assert.Single(_alerts.States, s => s.RuleKey == "backup.failure").Level);

        // Sem política, mas com backup verificado antes da falha: também é do BIM (lista local do agente).
        var other = await DatabaseAsync("Outro");
        _dbs.Backups.Add(Bonomi.BIM.Domain.Replication.BackupRecord.Succeeded(other.Id, _server.Id, Bonomi.BIM.Domain.Replication.BackupType.Full,
            new Bonomi.BIM.Domain.Replication.BackupDetails("x.bak", "/b/x.bak", 1, new string('a', 64), 1, 2, 1, 0, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), _clock.UtcNow.AddHours(-2), _clock.UtcNow.AddHours(-2)), null, _clock.UtcNow.AddHours(-2)));
        FailedBackups(other.Id, 3);
        await StepAsync();
        Assert.Equal(2, _alerts.States.Count(s => s.RuleKey == "backup.failure" && s.Level == AlertLevel.Critical));
    }

    private Bonomi.BIM.Domain.Agents.AgentCommand RestoreTest(bool ok, int minutesAgo)
    {
        var c = Bonomi.BIM.Domain.Agents.AgentCommand.Create(_server.Agent!.Id, Bonomi.BIM.Domain.Agents.AgentCommandType.RestoreTest, "{}",
            Guid.NewGuid().ToString(), Guid.NewGuid(), _clock.UtcNow.AddMinutes(-minutesAgo), TimeSpan.FromHours(1), target: "database/FiadoDigital");
        c.MarkDispatched(_clock.UtcNow.AddMinutes(-minutesAgo));
        c.MarkRunning(_clock.UtcNow.AddMinutes(-minutesAgo));
        if (ok) c.Complete("{}", _clock.UtcNow.AddMinutes(-minutesAgo + 1)); else c.Fail("CHECKDB encontrou erros", _clock.UtcNow.AddMinutes(-minutesAgo + 1));
        _commands.Commands.Add(c);
        return c;
    }

    [Fact, Trait("Req", "RF077")]
    public async Task Failed_restore_test_is_critical_at_once_and_clears_when_the_next_one_passes()
    {
        await ServerAsync();
        await new Bonomi.BIM.Application.Databases.DatabaseService(_servers, _dbs, _commands, _audit, _clock).ReportDatabasesAsync(
            _server.Agent!.Id, _server.Agent.CertificateThumbprint!, [new("MSSQLSERVER", "16.0", "Express", 4, "FiadoDigital", "ONLINE", "FULL", 1, 1, 1, 0)], default);
        RestoreTest(ok: false, minutesAgo: 10);

        await StepAsync();
        var state = Assert.Single(_alerts.States, s => s.RuleKey == "restore.test.failed");
        Assert.Equal(AlertLevel.Critical, state.Level);
        Assert.Contains("CHECKDB", state.Message);
        Assert.Contains(_alerts.Incidents, i => i.IsOpen);

        RestoreTest(ok: true, minutesAgo: 1);
        await StepAsync();
        Assert.Equal(AlertLevel.Normal, Assert.Single(_alerts.States, s => s.RuleKey == "restore.test.failed").Level);
    }

    [Fact]
    public async Task Server_in_maintenance_raises_nothing()
    {
        await ServerAsync();
        _server.SetMaintenance(true, Now);
        Metrics(cpu: 99, disk: 99);
        _clock.UtcNow = Now.AddSeconds(200);
        await _sut.EvaluateAsync(default);
        Assert.Empty(_alerts.Incidents);
    }

    [Fact, Trait("Req", "RF117"), Trait("Req", "RF119")]
    public async Task Failing_health_check_and_expiring_certificate_open_an_application_incident()
    {
        var app = await _applications.CreateAsync(ApplicationServiceTests.Fiado(), Ops, default);
        var lastRun = new Dictionary<Guid, DateTimeOffset>();
        _probe.CertificateExpiresAt = Now.AddDays(5);
        _probe.Up = false;
        for (var i = 0; i < 3; i++)
        {
            await _applications.RunDueChecksAsync(_probe, lastRun, default);
            _clock.UtcNow = _clock.UtcNow.AddSeconds(15);
        }
        await _sut.EvaluateAsync(default);

        var incident = Assert.Single(_alerts.Incidents);
        Assert.Equal($"application/{app.Id}", incident.RootResource);
        Assert.Equal(AlertLevel.Critical, incident.Severity);
        Assert.Contains(incident.Alerts, a => a.RuleKey == "ssl.expiry");
        Assert.Equal(2, incident.Alerts.Count(a => a.RuleKey == "health.failures"));
    }

    [Fact, Trait("Req", "RF123")]
    public async Task Application_in_maintenance_raises_nothing()
    {
        var app = await _applications.CreateAsync(ApplicationServiceTests.Fiado(), Ops, default);
        await _applications.ScheduleMaintenanceAsync(app.Id, new ScheduleMaintenanceRequest(Now, Now.AddHours(1), "deploy"), Ops, default);
        _probe.Up = false;
        var lastRun = new Dictionary<Guid, DateTimeOffset>();
        for (var i = 0; i < 3; i++) { await _applications.RunDueChecksAsync(_probe, lastRun, default); _clock.UtcNow = _clock.UtcNow.AddSeconds(15); }
        await _sut.EvaluateAsync(default);
        Assert.Empty(_alerts.Incidents);
    }

    [Fact, Trait("Req", "RF135"), Trait("Req", "RF136"), Trait("Req", "RF138")]
    public async Task Operator_acknowledges_notes_and_resolves_with_root_cause()
    {
        await ServerAsync();
        await ChannelsAsync();
        Metrics(cpu: 95);
        await StepAsync();
        var id = _alerts.Incidents.Single().Id;

        await _sut.AcknowledgeAsync(id, Ops, default);
        await _sut.AssignAsync(id, "dba@bonomi", Ops, default);
        await _sut.AddNoteAsync(id, "processo de relatório travado", Ops, default);
        await Assert.ThrowsAsync<DomainException>(() => _sut.ResolveAsync(id, " ", Ops, default));
        var resolved = await _sut.ResolveAsync(id, "relatório reiniciado", Ops, default);

        Assert.Equal("Resolved", resolved.Status);
        Assert.Equal("dba@bonomi", resolved.Assignee);
        Assert.Equal(["opened", "acknowledged", "assigned", "note", "resolved"], resolved.Timeline.Select(e => e.Kind));
        Assert.Contains(_alerts.Deliveries, d => d.Event == NotificationEvent.Resolved);
        Assert.Contains("relatório reiniciado", await _sut.ReportAsync(id, default));
        Assert.Equal(["incident.acknowledge", "incident.assign", "incident.note", "incident.resolve"],
            _audit.Entries.Where(e => e.Action.StartsWith("incident.") && e.Action != "incident.open").Select(e => e.Action));

        // Estado zerado: CPU ainda alta reabre como incidente novo.
        await StepAsync();
        Assert.Equal(2, _alerts.Incidents.Count);
    }

    [Fact, Trait("Req", "RF131"), Trait("Req", "RF133")]
    public async Task Outbox_retries_failures_and_gives_up_after_five_attempts()
    {
        await ServerAsync();
        await ChannelsAsync();
        Metrics(cpu: 95);
        await StepAsync();
        _webhook.FailNext = 1;

        await _sut.DispatchAsync(default);
        Assert.Single(_telegram.Sent);
        Assert.Empty(_webhook.Sent);
        var webhook = _alerts.Deliveries.Single(d => d.Channel == NotificationChannelKind.Webhook);
        Assert.Equal(DeliveryStatus.Pending, webhook.Status);

        await _sut.DispatchAsync(default); // antes da espera: nada
        Assert.Empty(_webhook.Sent);
        _clock.UtcNow = _clock.UtcNow.AddSeconds(16);
        await _sut.DispatchAsync(default);
        Assert.Equal("s3gredo", Assert.Single(_webhook.Sent).Secret);
        Assert.Equal(DeliveryStatus.Sent, webhook.Status);

        _webhook.FailNext = 99;
        var d = NotificationDelivery.Create(null, NotificationChannelKind.Webhook, NotificationEvent.Opened, "s", "b", "{}", _clock.UtcNow);
        _alerts.Deliveries.Add(d);
        for (var i = 0; i < 5; i++) { _clock.UtcNow = _clock.UtcNow.AddMinutes(5); await _sut.DispatchAsync(default); }
        Assert.Equal(DeliveryStatus.Failed, d.Status);
        Assert.Equal(5, d.Attempts);
    }

    [Fact, Trait("Req", "RF128")]
    public async Task Channel_secret_is_never_returned_and_test_reports_errors()
    {
        var dto = await _sut.SaveChannelAsync("webhook", new SaveNotificationChannelRequest(true, new Dictionary<string, string> { ["url"] = "https://hooks.example/bim", ["evil"] = "x" }, "s3gredo"), Ops, default);
        Assert.True(dto.SecretConfigured);
        Assert.False(dto.Settings.ContainsKey("evil"));
        Assert.Equal("enc:s3gredo", _alerts.Channels.Single().ProtectedSecret);
        Assert.DoesNotContain(_audit.Entries, e => e.Details?.Contains("s3gredo") == true);

        await _sut.SaveChannelAsync("webhook", new SaveNotificationChannelRequest(true, new Dictionary<string, string> { ["url"] = "https://hooks.example/v2" }, null), Ops, default);
        Assert.Equal("enc:s3gredo", _alerts.Channels.Single().ProtectedSecret); // mantido

        _webhook.FailNext = 1;
        Assert.Contains("503", await _sut.TestChannelAsync("webhook", Ops, default));
        Assert.Null(await _sut.TestChannelAsync("webhook", Ops, default));
        await Assert.ThrowsAsync<DomainException>(() => _sut.SaveChannelAsync("webhook",
            new SaveNotificationChannelRequest(true, new Dictionary<string, string> { ["url"] = "http://hooks.example" }, null), Ops, default));
        await Assert.ThrowsAsync<ConflictException>(() => _sut.TestChannelAsync("email", Ops, default));
    }

    [Fact, Trait("Req", "RF139")]
    public async Task Metrics_cover_the_period()
    {
        await ServerAsync();
        Metrics(cpu: 95);
        await StepAsync();
        var id = _alerts.Incidents.Single().Id;
        _clock.UtcNow = _clock.UtcNow.AddMinutes(2);
        await _sut.AcknowledgeAsync(id, Ops, default);
        var m = await _sut.MetricsAsync(7, default);
        Assert.Equal(1, m.Total);
        Assert.Equal(1, m.Open);
        Assert.Equal(120, m.MeanTimeToAcknowledgeSeconds);
    }
}
