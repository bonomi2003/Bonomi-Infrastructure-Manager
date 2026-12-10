using System.Net;
using System.Net.Http.Json;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Databases;
using Bonomi.BIM.Contracts.Docker;
using Bonomi.BIM.Contracts.Users;
using Microsoft.AspNetCore.SignalR.Client;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Sprint 4 sobre a API real: inventário SQL e backups via mTLS, backup manual, permissões e tempo real.</summary>
[Trait("Req", "RF064")]
public sealed class DatabaseApiTests : IClassFixture<KestrelBimFactory>, IDisposable
{
    private readonly KestrelBimFactory _f;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bim-db-{Guid.NewGuid()}");
    private static readonly Guid Fork = Guid.NewGuid();

    public DatabaseApiTests(KestrelBimFactory f)
    {
        _f = f;
        _f.StartServer();
    }

    private static DatabaseReport Db(string name, string recovery = "FULL")
        => new("MSSQLSERVER", "16.0.4135.4", "Express Edition (64-bit)", 4, name, "ONLINE", recovery, 2_000_000_000, 300_000_000, 10_000_000, 2);

    // LSN real (numeric 25,0) acima da precisão de double: precisa chegar intacto.
    private const decimal BigLsn = 46000000123456700001m;

    private static BackupReport Backup(string type, decimal first, decimal last, Guid? command = null)
        => new("MSSQLSERVER", "FiadoDigital", type, true, null, $"F_{last}.bak", $"/b/F_{last}.bak", 8192, new string('e', 64),
            first, last, first, 0, Fork, Fork, Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(-3), DateTimeOffset.UtcNow, command);

    private async Task<(Guid ServerId, GrpcAgentGatewayClient Gateway, DatabaseDto Db)> AgentWithDatabasesAsync(string name)
    {
        var (serverId, _, store) = await _f.EnrollMtlsAgentAsync(name, _dir);
        var gateway = new GrpcAgentGatewayClient(_f.GatewayUrl, store);
        await gateway.ReportDatabasesAsync([Db("FiadoDigital"), Db("Simples", "SIMPLE")], default);
        var admin = await _f.RestClientAsync();
        var list = await admin.GetFromJsonAsync<List<DatabaseDto>>($"api/v1/databases?serverId={serverId}");
        return (serverId, gateway, list!.Single(d => d.Name == "FiadoDigital"));
    }

    [Fact, Trait("Req", "RF051")]
    public async Task Databases_reported_over_mtls_are_listed()
    {
        var (serverId, gateway, db) = await AgentWithDatabasesAsync("SQL-A1");
        using var _ = gateway;

        Assert.Equal(serverId, db.ServerId);
        Assert.True(db.IsExpress);
        Assert.Equal("Full", db.RecoveryModel);
        Assert.Equal("NoFullBackup", db.BackupChain.State);
        Assert.Equal("Ok", db.ExpressLimitStatus);
    }

    [Fact, Trait("Req", "RF076")]
    public async Task Backups_reported_over_mtls_keep_exact_lsns_and_form_the_chain()
    {
        var (_, gateway, db) = await AgentWithDatabasesAsync("SQL-A2");
        using var _ = gateway;

        await gateway.ReportBackupAsync(Backup("Full", BigLsn, BigLsn + 1000), default);
        await gateway.ReportBackupAsync(Backup("TransactionLog", BigLsn + 500, BigLsn + 2000), default);

        var admin = await _f.RestClientAsync();
        var backups = await admin.GetFromJsonAsync<List<BackupDto>>($"api/v1/databases/{db.Id}/backups");
        Assert.Equal(2, backups!.Count);
        Assert.Contains(backups, b => b.LastLsn == "46000000123456702001");
        var detail = await admin.GetFromJsonAsync<DatabaseDto>($"api/v1/databases/{db.Id}");
        Assert.Equal("Healthy", detail!.BackupChain.State);
        var audit = await admin.GetFromJsonAsync<AuditPage>("api/v1/audit?take=500");
        Assert.Contains(audit!.Items, a => a.Action == "database.backup.log" && a.Result == "Success");
    }

    [Fact, Trait("Req", "RF068")]
    public async Task Manual_backup_is_delivered_to_the_agent_and_linked_to_the_result()
    {
        var (_, gateway, db) = await AgentWithDatabasesAsync("SQL-A3");
        using var _ = gateway;
        var admin = await _f.RestClientAsync();

        var resp = await admin.PostAsJsonAsync($"api/v1/databases/{db.Id}/backups", new RequestBackupRequest("Full"));
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        var accepted = (await resp.Content.ReadFromJsonAsync<OperationAcceptedDto>())!;
        Assert.Equal("BackupFull", accepted.OperationType);

        var cmd = Assert.Single(await gateway.PullCommandsAsync(10, default));
        Assert.Equal("BackupFull", cmd.Type);
        Assert.Contains("FiadoDigital", cmd.Payload);
        await gateway.ReportBackupAsync(Backup("Full", 10, 20, cmd.Id), default);
        await gateway.ReportCommandResultAsync(AgentCommandResult.Success(cmd.Id, "F_20.bak"), default);

        var op = await admin.GetFromJsonAsync<OperationDto>($"api/v1/operations/{accepted.OperationId}");
        Assert.Equal("Succeeded", op!.Status);
        var backups = await admin.GetFromJsonAsync<List<BackupDto>>($"api/v1/databases/{db.Id}/backups");
        Assert.Equal(accepted.OperationId, Assert.Single(backups!).OperationId);
    }

    [Fact]
    public async Task Log_backup_of_simple_database_returns_409()
    {
        var (serverId, gateway, _) = await AgentWithDatabasesAsync("SQL-A4");
        using var _ = gateway;
        var admin = await _f.RestClientAsync();
        var simple = (await admin.GetFromJsonAsync<List<DatabaseDto>>($"api/v1/databases?serverId={serverId}"))!.Single(d => d.Name == "Simples");

        var resp = await admin.PostAsJsonAsync($"api/v1/databases/{simple.Id}/backups", new RequestBackupRequest("Log"));
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
    }

    [Fact, Trait("Req", "RNF005")]
    public async Task Devops_can_read_but_cannot_run_backups()
    {
        var (_, gateway, db) = await AgentWithDatabasesAsync("SQL-A5");
        using var _ = gateway;
        var admin = await _f.RestClientAsync();
        const string password = "DevOps!Senha-Forte1";
        (await admin.PostAsJsonAsync("api/v1/users", new CreateUserRequest("devops-db@bim.test", password, ["DevOps"]))).EnsureSuccessStatusCode();
        var devops = await _f.RestClientAsync("devops-db@bim.test", password);

        Assert.Equal(HttpStatusCode.OK, (await devops.GetAsync($"api/v1/databases/{db.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await devops.PostAsJsonAsync($"api/v1/databases/{db.Id}/backups", new RequestBackupRequest("Full"))).StatusCode);
    }

    [Fact, Trait("Req", "RF010")]
    public async Task Hub_pushes_database_and_backup_events()
    {
        var (serverId, gateway, _) = await AgentWithDatabasesAsync("SQL-A6");
        using var _ = gateway;
        var token = await _f.LoginTokenAsync();
        await using var hub = new HubConnectionBuilder()
            .WithUrl($"{_f.RestUrl}hubs/dashboard", o => o.AccessTokenProvider = () => Task.FromResult<string?>(token)).Build();
        var dbs = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backup = new TaskCompletionSource<BackupDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<Guid>("databasesChanged", id => { if (id == serverId) dbs.TrySetResult(id); });
        hub.On<BackupDto>("backupRecorded", b => { if (b.ServerId == serverId) backup.TrySetResult(b); });
        await hub.StartAsync();

        await gateway.ReportBackupAsync(Backup("Full", 1, 2), default);

        Assert.Equal("Verified", (await backup.Task.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Equal(serverId, await dbs.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact, Trait("Req", "RF063")]
    public async Task Backup_policy_is_edited_by_dba_and_delivered_to_the_agent_over_mtls()
    {
        var (_, gateway, db) = await AgentWithDatabasesAsync("SQL-A7");
        using var _ = gateway;
        var admin = await _f.RestClientAsync();

        var initial = await admin.GetFromJsonAsync<BackupPolicyDto>($"api/v1/databases/{db.Id}/backup-policy");
        Assert.True(initial!.IsDefault);
        Assert.Equal(("02:00", 30, 6, "Sunday"), (initial.FullAtUtc, initial.LogIntervalSeconds, initial.DifferentialIntervalHours, initial.RestoreTestDay));

        var req = new SaveBackupPolicyRequest("01:30", true, 60, 4, 1, "03:00", 30, 7, 7, 12, true, "Saturday", "05:00");
        var saved = await (await admin.PutAsJsonAsync($"api/v1/databases/{db.Id}/backup-policy", req)).EnsureSuccessStatusCode()
            .Content.ReadFromJsonAsync<BackupPolicyDto>();
        Assert.False(saved!.IsDefault);

        var policies = await gateway.GetBackupPoliciesAsync(default);
        var fiado = Assert.Single(policies!, p => p.DatabaseName == "FiadoDigital");
        Assert.Equal(("01:30", 60, 4, true), (fiado.FullAtUtc, fiado.LogIntervalSeconds, fiado.DifferentialIntervalHours, fiado.RetentionEnabled));
        Assert.Equal(30, Assert.Single(policies!, p => p.DatabaseName == "Simples").LogIntervalSeconds); // padrão

        var invalid = await admin.PutAsJsonAsync($"api/v1/databases/{db.Id}/backup-policy", req with { LogIntervalSeconds = 5 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact, Trait("Req", "RNF005")]
    public async Task Devops_cannot_change_the_backup_policy()
    {
        var (_, gateway, db) = await AgentWithDatabasesAsync("SQL-A8");
        using var _ = gateway;
        var admin = await _f.RestClientAsync();
        const string password = "DevOps!Senha-Forte2";
        (await admin.PostAsJsonAsync("api/v1/users", new CreateUserRequest("devops-pol@bim.test", password, ["DevOps"]))).EnsureSuccessStatusCode();
        var devops = await _f.RestClientAsync("devops-pol@bim.test", password);

        Assert.Equal(HttpStatusCode.OK, (await devops.GetAsync($"api/v1/databases/{db.Id}/backup-policy")).StatusCode);
        var req = new SaveBackupPolicyRequest("01:30", true, 60, 4, 1, "03:00", 30, 7, 7, 12, true, null, "05:00");
        Assert.Equal(HttpStatusCode.Forbidden, (await devops.PutAsJsonAsync($"api/v1/databases/{db.Id}/backup-policy", req)).StatusCode);
    }

    [Fact, Trait("Req", "RF074")]
    public async Task Point_in_time_restore_is_planned_and_queued_for_the_agent()
    {
        var (_, gateway, db) = await AgentWithDatabasesAsync("SQL-A9");
        using var _ = gateway;
        var t = DateTimeOffset.UtcNow;
        await gateway.ReportBackupAsync(Backup("Full", 10, 20) with { StartedAt = t.AddMinutes(-30), FinishedAt = t.AddMinutes(-29) }, default);
        await gateway.ReportBackupAsync(Backup("TransactionLog", 15, 30) with { StartedAt = t.AddMinutes(-11), FinishedAt = t.AddMinutes(-10) }, default);
        var admin = await _f.RestClientAsync();

        var window = await admin.GetFromJsonAsync<RecoveryWindowDto>($"api/v1/databases/{db.Id}/recovery-window");
        Assert.NotNull(window!.Latest);

        var req = new PointInTimeRestoreRequest(t.AddMinutes(-20), "FiadoDigital_copia");
        var plan = await (await admin.PostAsJsonAsync($"api/v1/databases/{db.Id}/point-in-time/preview", req)).EnsureSuccessStatusCode()
            .Content.ReadFromJsonAsync<PointInTimePlanDto>();
        Assert.Equal(2, plan!.Files.Count);

        var resp = await admin.PostAsJsonAsync($"api/v1/databases/{db.Id}/point-in-time", req);
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        var history = await admin.GetFromJsonAsync<List<PointInTimeRestoreDto>>($"api/v1/databases/{db.Id}/point-in-time");
        Assert.Equal("FiadoDigital_copia", Assert.Single(history!).TargetDatabase);

        var tooLate = await admin.PostAsJsonAsync($"api/v1/databases/{db.Id}/point-in-time/preview", req with { PointInTime = t.AddMinutes(-1) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLate.StatusCode);

        const string password = "DevOps!Senha-Forte3";
        (await admin.PostAsJsonAsync("api/v1/users", new CreateUserRequest("devops-pit@bim.test", password, ["DevOps"]))).EnsureSuccessStatusCode();
        var devops = await _f.RestClientAsync("devops-pit@bim.test", password);
        Assert.Equal(HttpStatusCode.Forbidden, (await devops.PostAsJsonAsync($"api/v1/databases/{db.Id}/point-in-time", req)).StatusCode);
    }

    [Fact, Trait("Req", "RF052"), Trait("Req", "RF056")]
    public async Task Options_diagnostics_and_new_database_over_the_api()
    {
        var (serverId, _, store) = await _f.EnrollMtlsAgentAsync("SQL-15", _dir);
        using var gateway = new GrpcAgentGatewayClient(_f.GatewayUrl, store);
        await gateway.ReportDatabasesAsync([Db("LabDb") with { AutoClose = true, AutoShrink = false, PageVerify = "CHECKSUM", BlockedSessions = 1, LongestBlockSeconds = 35 }], default);
        var admin = await _f.RestClientAsync();
        var lab = (await admin.GetFromJsonAsync<List<DatabaseDto>>($"api/v1/databases?serverId={serverId}"))!.Single();
        Assert.Equal(["AUTO_CLOSE ligado"], lab.OptionWarnings);
        Assert.Equal(35, lab.LongestBlockSeconds);

        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"api/v1/databases/{lab.Id}/fix-options", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsJsonAsync($"api/v1/databases/servers/{serverId}/diagnostics", new SqlDiagnosticsRequest("blocking"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"api/v1/databases/servers/{serverId}/diagnostics", new SqlDiagnosticsRequest("tudo"))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsJsonAsync($"api/v1/databases/servers/{serverId}", new CreateDatabaseRequest("Relatorios"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"api/v1/databases/servers/{serverId}", new CreateDatabaseRequest("x]; drop"))).StatusCode);

        var types = (await gateway.PullCommandsAsync(10, default)).Select(c => c.Type).ToList();
        Assert.Equal(["SetDatabaseOption", "SqlDiagnostics", "CreateDatabase"], types);
    }

    [Fact, Trait("Req", "RNF005")]
    public async Task Diagnose_and_manage_need_their_permissions()
    {
        var (serverId, gateway, db) = await AgentWithDatabasesAsync("SQL-16");
        using var _ = gateway;
        var admin = await _f.RestClientAsync();
        const string password = "Operador!Senha-Forte1";
        (await admin.PostAsJsonAsync("api/v1/users", new CreateUserRequest("op-sql@bim.test", password, ["Operator"]))).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("api/v1/users", new CreateUserRequest("viewer-sql@bim.test", password, ["Viewer"]))).EnsureSuccessStatusCode();
        var op = await _f.RestClientAsync("op-sql@bim.test", password);
        var viewer = await _f.RestClientAsync("viewer-sql@bim.test", password);

        Assert.Equal(HttpStatusCode.Accepted, (await op.PostAsJsonAsync($"api/v1/databases/servers/{serverId}/diagnostics", new SqlDiagnosticsRequest("queries", "cpu"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync($"api/v1/databases/servers/{serverId}", new CreateDatabaseRequest("Novo"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"api/v1/databases/servers/{serverId}/diagnostics", new SqlDiagnosticsRequest("queries"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsync($"api/v1/databases/{db.Id}/fix-options", null)).StatusCode);
    }
}
