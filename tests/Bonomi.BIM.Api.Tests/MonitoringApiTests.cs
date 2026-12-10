using System.Net;
using System.Net.Http.Json;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Monitoring;
using Bonomi.BIM.Contracts.Monitoring;
using Bonomi.BIM.Contracts.Users;
using Bonomi.BIM.Infrastructure.Monitoring;
using Microsoft.Extensions.DependencyInjection;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Sprint 7 sobre a API: aplicações, health checks reais, incidentes, canais e auditoria (SDD §17.6).</summary>
[Trait("Module", "MOD-09")]
public sealed class MonitoringApiTests : IClassFixture<BimApiFactory>, IClassFixture<FakeTargetServer>
{
    private readonly BimApiFactory _f;
    private readonly FakeTargetServer _target;

    public MonitoringApiTests(BimApiFactory f, FakeTargetServer target)
    {
        _f = f;
        _target = target;
    }

    private async Task<HttpClient> UserAsync(string email, params string[] roles)
    {
        var admin = await _f.CreateAdminClientAsync();
        var resp = await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest(email, "Us3r!Senha-Forte", roles));
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
        return await _f.CreateClientForAsync(email, "Us3r!Senha-Forte");
    }

    private SaveApplicationRequest App(string name, string path) => new(name, Bonomi.BIM.Domain.Environments.DefaultEnvironment.EnvironmentId, "teste", null, ["LabDb"],
        [new HealthEndpointRequest("Live", $"{_target.HttpUrl}{path}", 200, 2000, 1000, 15)]);

    private async Task RunChecksAsync(int times)
    {
        for (var i = 0; i < times; i++)
        {
            using var scope = _f.Services.CreateScope();
            using var probe = new HttpHealthProbe(scope.ServiceProvider.GetRequiredService<IClock>());
            await scope.ServiceProvider.GetRequiredService<ApplicationService>().RunDueChecksAsync(probe, new Dictionary<Guid, DateTimeOffset>(), default);
        }
    }

    private async Task EvaluateAsync()
    {
        using var scope = _f.Services.CreateScope();
        var alerts = scope.ServiceProvider.GetRequiredService<AlertService>();
        await alerts.EnsureRulesAsync(default);
        await alerts.EvaluateAsync(default);
    }

    [Fact]
    public async Task Applications_crud_respects_permissions()
    {
        var op = await UserAsync("op-apps@bim.test", "Operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/v1/applications", App("Negado", "/health/live"))).StatusCode);

        var devops = await UserAsync("devops-apps@bim.test", "DevOps");
        var created = await devops.PostAsJsonAsync("/api/v1/applications", App("Portal", "/health/live"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var app = (await created.Content.ReadFromJsonAsync<ApplicationDto>())!;
        Assert.Equal("Live", Assert.Single(app.Endpoints).Kind);

        var bad = await devops.PostAsJsonAsync("/api/v1/applications", App("Ruim", "/x") with
        {
            Endpoints = [new HealthEndpointRequest("Live", "ftp://nope", 200, 2000, 1000, 15)],
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var updated = await devops.PutAsJsonAsync($"/api/v1/applications/{app.Id}", App("Portal 2", "/health/live"));
        Assert.Equal("Portal 2", (await updated.Content.ReadFromJsonAsync<ApplicationDto>())!.Name);
        Assert.Contains(await op.GetFromJsonAsync<List<ApplicationDto>>("/api/v1/applications") ?? [], a => a.Id == app.Id);

        var maint = await devops.PostAsJsonAsync($"/api/v1/applications/{app.Id}/maintenance",
            new ScheduleMaintenanceRequest(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), "Deploy"));
        var withWindow = (await maint.Content.ReadFromJsonAsync<ApplicationDto>())!;
        Assert.Equal("Maintenance", withWindow.Health);
        var ended = await devops.DeleteAsync($"/api/v1/applications/{app.Id}/maintenance/{withWindow.Maintenance[0].Id}");
        Assert.NotEqual("Maintenance", (await ended.Content.ReadFromJsonAsync<ApplicationDto>())!.Health);

        Assert.Equal(HttpStatusCode.NoContent, (await devops.DeleteAsync($"/api/v1/applications/{app.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await op.GetAsync($"/api/v1/applications/{app.Id}")).StatusCode);
    }

    [Fact]
    public async Task Real_checks_feed_status_history_outages_and_availability()
    {
        var admin = await _f.CreateAdminClientAsync();
        var app = (await (await admin.PostAsJsonAsync("/api/v1/applications", App("Saudável", "/health/live"))).Content.ReadFromJsonAsync<ApplicationDto>())!;
        await RunChecksAsync(2);

        var now = (await admin.GetFromJsonAsync<ApplicationDto>($"/api/v1/applications/{app.Id}"))!;
        Assert.Equal("Healthy", now.Endpoints[0].Health);
        Assert.Equal("Healthy", now.Health);
        Assert.Equal(2, (await admin.GetFromJsonAsync<List<HealthCheckDto>>($"/api/v1/applications/{app.Id}/checks"))!.Count);
        Assert.Empty((await admin.GetFromJsonAsync<List<OutageDto>>($"/api/v1/applications/{app.Id}/outages"))!);
        Assert.NotNull((await admin.GetFromJsonAsync<AvailabilityDto>($"/api/v1/applications/{app.Id}/availability?days=7"))!.Percent);
    }

    [Fact]
    public async Task Failing_health_check_opens_incident_that_is_handled_and_resolved()
    {
        var admin = await _f.CreateAdminClientAsync();
        var app = (await (await admin.PostAsJsonAsync("/api/v1/applications", App("Fora do ar", "/health/ready"))).Content.ReadFromJsonAsync<ApplicationDto>())!;
        await RunChecksAsync(3);
        await EvaluateAsync();

        var state = (await admin.GetFromJsonAsync<ApplicationDto>($"/api/v1/applications/{app.Id}"))!;
        Assert.Equal("Down", state.Health);
        Assert.Contains(await admin.GetFromJsonAsync<List<AlertStateDto>>("/api/v1/alerts") ?? [], a => a.RootResource == $"application/{app.Id}");
        Assert.Single((await admin.GetFromJsonAsync<List<OutageDto>>($"/api/v1/applications/{app.Id}/outages"))!);

        var incidents = (await admin.GetFromJsonAsync<List<IncidentDto>>("/api/v1/incidents?status=open"))!;
        var incident = incidents.Single(i => i.RootResource == $"application/{app.Id}");
        Assert.Equal("Critical", incident.Severity);

        var op = await UserAsync("op-inc@bim.test", "Operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PutAsJsonAsync("/api/v1/alert-rules/health.failures", new UpdateAlertRuleRequest(2, 3, 1, true))).StatusCode);
        var acked = await op.PostAsync($"/api/v1/incidents/{incident.Id}/acknowledge", null);
        Assert.Equal("Acknowledged", (await acked.Content.ReadFromJsonAsync<IncidentDto>())!.Status);
        await op.PostAsJsonAsync($"/api/v1/incidents/{incident.Id}/assign", new AssignIncidentRequest("op-inc@bim.test"));
        await op.PostAsJsonAsync($"/api/v1/incidents/{incident.Id}/notes", new IncidentNoteRequest("Reiniciando o pool"));
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsJsonAsync($"/api/v1/incidents/{incident.Id}/resolve", new ResolveIncidentRequest(" "))).StatusCode);
        var resolved = (await (await op.PostAsJsonAsync($"/api/v1/incidents/{incident.Id}/resolve", new ResolveIncidentRequest("Pool travado"))).Content.ReadFromJsonAsync<IncidentDto>())!;
        Assert.Equal("Resolved", resolved.Status);
        Assert.Equal("op-inc@bim.test", resolved.Assignee);
        Assert.Contains(resolved.Timeline, e => e.Text == "Reiniciando o pool");

        var report = await op.GetStringAsync($"/api/v1/incidents/{incident.Id}/report");
        Assert.Contains("Pool travado", report);
        Assert.StartsWith("# ", report);
        var metrics = (await op.GetFromJsonAsync<IncidentMetricsDto>("/api/v1/incidents/metrics?days=30"))!;
        Assert.True(metrics.Total >= 1);
        Assert.NotNull(metrics.MeanTimeToResolveSeconds);
    }

    [Fact]
    public async Task Channel_secret_is_never_returned_and_test_reaches_webhook()
    {
        var admin = await _f.CreateAdminClientAsync();
        var devops = await UserAsync("devops-ch@bim.test", "DevOps");
        Assert.Equal(HttpStatusCode.Forbidden, (await devops.GetAsync("/api/v1/notification-channels")).StatusCode);

        var save = await admin.PutAsJsonAsync("/api/v1/notification-channels/webhook",
            new SaveNotificationChannelRequest(true, new Dictionary<string, string> { ["url"] = $"{_target.HttpUrl}/api-hook" }, "segredo-super"));
        Assert.True(save.IsSuccessStatusCode, await save.Content.ReadAsStringAsync());
        var body = await save.Content.ReadAsStringAsync();
        Assert.DoesNotContain("segredo-super", body);
        Assert.True((await save.Content.ReadFromJsonAsync<NotificationChannelDto>())!.SecretConfigured);
        Assert.DoesNotContain("segredo-super", await admin.GetStringAsync("/api/v1/notification-channels"));

        var test = (await (await admin.PostAsync("/api/v1/notification-channels/webhook/test", null)).Content.ReadFromJsonAsync<ChannelTestResult>())!;
        Assert.True(test.Ok, test.Error);
        var got = _target.Received.Last(r => r.Path == "/api-hook");
        Assert.Equal(WebhookSender.Sign("segredo-super", got.Body), got.Headers["X-BIM-Signature"]);

        var badTelegram = await admin.PutAsJsonAsync("/api/v1/notification-channels/telegram",
            new SaveNotificationChannelRequest(true, new Dictionary<string, string>(), "123:abc"));
        Assert.Equal(HttpStatusCode.BadRequest, badTelegram.StatusCode);

        // RF129 (SDD §27): WhatsApp pela Evolution API; o teste manda para o servidor local.
        Assert.Contains((await admin.GetFromJsonAsync<List<NotificationChannelDto>>("/api/v1/notification-channels"))!, c => c.Kind == "WhatsApp");
        var badWhats = await admin.PutAsJsonAsync("/api/v1/notification-channels/whatsapp", new SaveNotificationChannelRequest(true,
            new Dictionary<string, string> { ["baseUrl"] = "http://evo.exemplo.com.br", ["instance"] = "bonomi", ["to"] = "5511999998888" }, "chave-evo"));
        Assert.Equal(HttpStatusCode.BadRequest, badWhats.StatusCode);
        var whats = await admin.PutAsJsonAsync("/api/v1/notification-channels/whatsapp", new SaveNotificationChannelRequest(true,
            new Dictionary<string, string> { ["baseUrl"] = _target.HttpUrl, ["instance"] = "bonomi", ["to"] = "5511999998888" }, "chave-evo"));
        Assert.Equal(HttpStatusCode.OK, whats.StatusCode);
        Assert.DoesNotContain("chave-evo", await whats.Content.ReadAsStringAsync());
        var whatsTest = (await (await admin.PostAsync("/api/v1/notification-channels/whatsapp/test", null)).Content.ReadFromJsonAsync<ChannelTestResult>())!;
        Assert.True(whatsTest.Ok, whatsTest.Error);
        Assert.Equal("chave-evo", _target.Received.Last(r => r.Path == "/message/sendText/bonomi").Headers["apikey"]);
    }

    [Fact]
    public async Task Audit_filters_paginate_and_export_csv()
    {
        var admin = await _f.CreateAdminClientAsync();
        for (var i = 0; i < 3; i++)
            await admin.PostAsJsonAsync("/api/v1/applications", App($"Auditada {i}", "/health/live"));

        var page = (await admin.GetFromJsonAsync<AuditPage>("/api/v1/audit?action=application.create&take=2"))!;
        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, e => Assert.StartsWith("application.create", e.Action));
        Assert.True(page.ChainValid);
        Assert.NotNull(page.NextBefore);
        var next = (await admin.GetFromJsonAsync<AuditPage>($"/api/v1/audit?action=application.create&take=2&before={page.NextBefore}"))!;
        Assert.All(next.Items, e => Assert.True(e.Sequence < page.NextBefore));
        Assert.Empty((await admin.GetFromJsonAsync<AuditPage>("/api/v1/audit?actor=ninguem-existe"))!.Items);

        var csv = await admin.GetAsync("/api/v1/audit/export?action=application.create");
        Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
        var text = await csv.Content.ReadAsStringAsync();
        Assert.StartsWith("sequence,at,actor", text.TrimStart('﻿'));
        Assert.Contains("application.create", text);

        var op = await UserAsync("op-audit@bim.test", "Operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/v1/audit/export")).StatusCode);
    }
}
