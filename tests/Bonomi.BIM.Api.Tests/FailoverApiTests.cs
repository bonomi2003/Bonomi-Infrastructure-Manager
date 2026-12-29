using System.Net;
using System.Net.Http.Json;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Failover;
using Bonomi.BIM.Contracts.Sync;
using Bonomi.BIM.Contracts.Users;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Sprint 6 sobre a API real: quórum por gRPC, pedido, aprovação de outra pessoa e orquestração (SDD §16).</summary>
[Trait("Module", "MOD-08")]
public sealed class FailoverApiTests : IClassFixture<KestrelBimFactory>, IDisposable
{
    private readonly KestrelBimFactory _f;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bim-failover-{Guid.NewGuid()}");

    public FailoverApiTests(KestrelBimFactory f)
    {
        _f = f;
        _f.StartServer();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static DatabaseReport Db(string name)
        => new("MSSQLSERVER", "16.0.4135.4", "Developer Edition (64-bit)", 4, name, "ONLINE", "FULL", 1_000_000, 300_000, 10_000, 1);

    private static readonly HeartbeatRequest Beat = new("Linux", 2, 1, 1, "1.6.0", null);

    private async Task<HttpClient> UserAsync(string email, params string[] roles)
    {
        var admin = await _f.RestClientAsync();
        var resp = await admin.PostAsJsonAsync("api/v1/users", new CreateUserRequest(email, "Us3r!Senha-Forte", roles));
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
        return await _f.RestClientAsync(email, "Us3r!Senha-Forte");
    }

    private sealed record Lab(Guid Primary, Guid Secondary, Guid Witness, GrpcAgentGatewayClient P, GrpcAgentGatewayClient S, GrpcAgentGatewayClient W,
        SyncGroupDto Group) : IDisposable
    {
        public void Dispose() { P.Dispose(); S.Dispose(); W.Dispose(); }
    }

    private async Task<Lab> LabAsync(string suffix)
    {
        var db = $"Fiado{suffix}";
        var (primaryId, _, ps) = await _f.EnrollMtlsAgentAsync($"FO-P{suffix}", _dir);
        var (secondaryId, _, ss) = await _f.EnrollMtlsAgentAsync($"FO-S{suffix}", _dir);
        var (witnessId, _, ws) = await _f.EnrollMtlsAgentAsync($"FO-W{suffix}", _dir);
        var lab = new Lab(primaryId, secondaryId, witnessId, new GrpcAgentGatewayClient(_f.GatewayUrl, ps), new GrpcAgentGatewayClient(_f.GatewayUrl, ss),
            new GrpcAgentGatewayClient(_f.GatewayUrl, ws), null!);
        await lab.P.ReportDatabasesAsync([Db(db)], default);
        var admin = await _f.RestClientAsync();
        var resp = await admin.PostAsJsonAsync("api/v1/sync-groups",
            new CreateSyncGroupRequest($"FO-{suffix}", primaryId, [db], [new SyncSecondaryRequest(secondaryId, $"/inbox/{suffix}")], 10));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var group = (await resp.Content.ReadFromJsonAsync<SyncGroupDto>())!;
        var settings = await admin.PutAsJsonAsync($"api/v1/sync-groups/{group.Id}/failover-settings", new FailoverSettingsRequest(
            [new MemberEndpointRequest(primaryId, "sql-p:1433"), new MemberEndpointRequest(secondaryId, "sql-s:1433")], [witnessId]));
        Assert.Equal(HttpStatusCode.NoContent, settings.StatusCode);
        return lab with { Group = group };
    }

    private static async Task PrimaryDownAsync(Lab lab, string db)
    {
        await lab.S.SendAsync(Beat, default);
        await lab.S.ReportSyncStatusAsync(new SyncStatusReport(lab.Group.Id,
            [new ReplicaStatusReport(db, "RESTORING", 46000000123456700001m, DateTimeOffset.UtcNow.AddSeconds(-20), 0, null, null)], [],
            Probe: new PrimaryProbeReport(true, 3, DateTimeOffset.UtcNow)), default);
        await lab.W.ReportSyncStatusAsync(new SyncStatusReport(lab.Group.Id, [], [], Probe: new PrimaryProbeReport(true, 3, DateTimeOffset.UtcNow)), default);
    }

    [Fact, Trait("Req", "RF103")]
    public async Task Only_approvers_approve_and_approvers_cannot_request()
    {
        var dba = await UserAsync($"dba-{Guid.NewGuid():N}@bim.test", "DatabaseAdmin");
        var approver = await UserAsync($"apr-{Guid.NewGuid():N}@bim.test", "Approver");

        Assert.Equal(HttpStatusCode.Forbidden, (await dba.PostAsync($"api/v1/failovers/{Guid.NewGuid()}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await approver.PostAsJsonAsync("api/v1/failovers",
            new CreateFailoverRequest(Guid.NewGuid(), Guid.NewGuid(), false, "ProviderPowerOff", "VPS desligada no painel", null))).StatusCode);
    }

    [Fact, Trait("Req", "RF103")]
    public async Task Single_operator_approves_the_own_rebuild_or_switch_with_a_fresh_totp()
    {
        using var lab = await LabAsync("Solo");
        var email = $"solo-{Guid.NewGuid():N}@bim.test";
        var key = await AccountApiTests.EnrollAsync(await UserAsync(email, "SuperAdmin"));
        var solo = await _f.RestClientAsync(email, "Us3r!Senha-Forte", Totp.Code(key, DateTimeOffset.UtcNow));
        var url = $"api/v1/sync-groups/{lab.Group.Id}/single-operator";

        var dba = await UserAsync($"dba-solo-{Guid.NewGuid():N}@bim.test", "DatabaseAdmin");
        Assert.Equal(HttpStatusCode.Forbidden, (await dba.PutAsJsonAsync(url, new SingleOperatorRequest(true, "123456"))).StatusCode);

        await PrimaryDownAsync(lab, "FiadoSolo");
        var requested = await solo.PostAsJsonAsync("api/v1/failovers",
            new CreateFailoverRequest(lab.Group.Id, lab.Secondary, false, "ProviderPowerOff", "VPS desligada no painel", null));
        Assert.True(requested.IsSuccessStatusCode, await requested.Content.ReadAsStringAsync());
        var op = (await requested.Content.ReadFromJsonAsync<FailoverDto>())!;
        var approve = $"api/v1/failovers/{op.Id}/approve";
        Assert.Equal(HttpStatusCode.BadRequest, (await solo.PostAsync(approve, null)).StatusCode); // modo desligado

        // O provedor aceita os intervalos vizinhos: usa códigos de intervalos diferentes para não esperar 30 s.
        var first = Totp.Code(key, DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.Forbidden, (await solo.PutAsJsonAsync(url, new SingleOperatorRequest(true, "abc"))).StatusCode);
        var on = await solo.PutAsJsonAsync(url, new SingleOperatorRequest(true, first));
        Assert.True(on.IsSuccessStatusCode, await on.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Forbidden, (await solo.PostAsync(approve, null)).StatusCode);
        var reused = await solo.PostAsJsonAsync(approve, new ApproveFailoverRequest(first));
        Assert.Equal(HttpStatusCode.Forbidden, reused.StatusCode);
        Assert.Contains("já foi usado", await reused.Content.ReadAsStringAsync());

        var ok = await solo.PostAsJsonAsync(approve, new ApproveFailoverRequest(Totp.Code(key, DateTimeOffset.UtcNow.AddSeconds(30))));
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
        Assert.True((await ok.Content.ReadFromJsonAsync<FailoverDto>())!.SelfApproved);
        Assert.Equal(email, (await solo.GetFromJsonAsync<SyncGroupDto>($"api/v1/sync-groups/{lab.Group.Id}"))!.SingleOperatorEnabledBy);
    }

    [Fact, Trait("Req", "RF102")]
    public async Task Automatic_failover_needs_approver_rights_and_reaches_the_primary_agent()
    {
        using var lab = await LabAsync("A");
        var url = $"api/v1/sync-groups/{lab.Group.Id}/automatic-failover";
        var dba = await UserAsync($"dba-auto-{Guid.NewGuid():N}@bim.test", "DatabaseAdmin");
        Assert.Equal(HttpStatusCode.Forbidden, (await dba.PutAsJsonAsync(url, new AutomaticFailoverRequest(true))).StatusCode);

        var admin = await _f.RestClientAsync();
        var off = (await admin.GetFromJsonAsync<AutomaticFailoverDto>(url))!;
        Assert.False(off.Enabled);
        Assert.Equal("Disabled", off.State);

        var on = await admin.PutAsJsonAsync(url, new AutomaticFailoverRequest(true, 120, 600, 30, lab.Secondary));
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        var dto = (await on.Content.ReadFromJsonAsync<AutomaticFailoverDto>())!;
        Assert.True(dto.Enabled);
        Assert.Equal(120, dto.DetectionSeconds);
        Assert.Equal(lab.Secondary, dto.PreferredTargetServerId);

        var assignment = Assert.Single(await lab.P.GetSyncAssignmentsAsync(default));
        Assert.True(assignment.Automatic);
        Assert.False(assignment.FenceRequested);
        Assert.Equal(["sql-s:1433"], assignment.PeerEndpoints);

        var invalid = await admin.PutAsJsonAsync(url, new AutomaticFailoverRequest(true, 5));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var disabled = (await (await admin.PutAsJsonAsync(url, new AutomaticFailoverRequest(false))).Content.ReadFromJsonAsync<AutomaticFailoverDto>())!;
        Assert.False(disabled.Enabled);
        Assert.False(Assert.Single(await lab.P.GetSyncAssignmentsAsync(default)).Automatic);
    }

    [Fact, Trait("Req", "RF113")]
    public async Task Rehearsal_over_the_api_lists_steps_changes_nothing_and_needs_failover_request()
    {
        using var lab = await LabAsync("R");
        var admin = await _f.RestClientAsync();

        var resp = await admin.PostAsJsonAsync("api/v1/failovers/rehearsals", new RehearsalRequest(lab.Group.Id, lab.Secondary, false));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var r = (await resp.Content.ReadFromJsonAsync<RehearsalDto>())!;
        Assert.Equal(7, r.Steps.Count);
        Assert.Equal($"FO-SR", r.TargetServerName);
        Assert.Contains(r.Steps, s => s.Type == "FencePrimary" && s.Status == "Warning");
        Assert.Empty(await admin.GetFromJsonAsync<List<FailoverDto>>($"api/v1/failovers?groupId={lab.Group.Id}") ?? []);
        var list = (await admin.GetFromJsonAsync<List<RehearsalDto>>($"api/v1/failovers/rehearsals?groupId={lab.Group.Id}"))!;
        Assert.Equal(r.Id, Assert.Single(list).Id);

        var viewer = await UserAsync($"viewer-r-{Guid.NewGuid():N}@bim.test", "Viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("api/v1/failovers/rehearsals", new RehearsalRequest(lab.Group.Id, lab.Secondary))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("api/v1/failovers/rehearsals", new RehearsalRequest(Guid.NewGuid(), lab.Secondary))).StatusCode);
    }

    [Fact, Trait("Req", "CT014")]
    public async Task Request_without_quorum_returns_409_with_the_reasons()
    {
        using var lab = await LabAsync("Q");
        var admin = await _f.RestClientAsync();
        var resp = await admin.PostAsJsonAsync("api/v1/failovers",
            new CreateFailoverRequest(lab.Group.Id, lab.Secondary, false, "ProviderPowerOff", "VPS desligada no painel do provedor", null));
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Contains("quórum", await resp.Content.ReadAsStringAsync());
    }

    [Fact, Trait("Req", "CT016")]
    public async Task Approved_failover_runs_to_the_end_through_agent_commands()
    {
        using var lab = await LabAsync("F");
        await PrimaryDownAsync(lab, "FiadoF");
        var admin = await _f.RestClientAsync();
        var approver = await UserAsync($"apr-{Guid.NewGuid():N}@bim.test", "Approver");

        var quorum = await admin.GetFromJsonAsync<QuorumDto>($"api/v1/sync-groups/{lab.Group.Id}/quorum");
        Assert.True(quorum!.Reached, string.Join(",", quorum.Voters.Select(v => $"{v.Kind}:{v.PrimaryUnavailable}")));

        var validation = await (await admin.PostAsJsonAsync("api/v1/failovers/validate", new ValidateFailoverRequest(lab.Group.Id, lab.Secondary)))
            .Content.ReadFromJsonAsync<FailoverValidationDto>();
        Assert.True(validation!.Allowed, string.Join(",", validation.Reasons));

        var created = await admin.PostAsJsonAsync("api/v1/failovers",
            new CreateFailoverRequest(lab.Group.Id, lab.Secondary, false, "ProviderPowerOff", "VPS desligada no painel do provedor", null));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var op = (await created.Content.ReadFromJsonAsync<FailoverDto>())!;

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"api/v1/failovers/{op.Id}/approve", null)).StatusCode); // quem pediu
        Assert.Equal(HttpStatusCode.OK, (await approver.PostAsync($"api/v1/failovers/{op.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"api/v1/failovers/{op.Id}/execute", null)).StatusCode);

        // O "agente" do secundário executa o que o orquestrador mandar.
        var seen = new List<string>();
        FailoverDto? current = null;
        for (var i = 0; i < 60 && current?.Status != "Succeeded"; i++)
        {
            await lab.S.SendAsync(Beat, default);
            foreach (var cmd in await lab.S.PullCommandsAsync(10, default))
            {
                seen.Add(cmd.Type);
                var result = cmd.Type == "RestoreLog" ? """{"FiadoF":{"lsn":"46000000123456700001","recoveryPoint":null}}""" : "ok";
                await lab.S.ReportCommandResultAsync(AgentCommandResult.Success(cmd.Id, result), default);
            }
            current = await admin.GetFromJsonAsync<FailoverDto>($"api/v1/failovers/{op.Id}");
            Assert.NotEqual("Blocked", current!.Status);
            await Task.Delay(500);
        }

        Assert.Equal("Succeeded", current!.Status);
        Assert.Equal(["RestoreLog", "PromoteReplica", "ValidatePrimary"], seen);
        var group = await admin.GetFromJsonAsync<SyncGroupDto>($"api/v1/sync-groups/{lab.Group.Id}");
        Assert.Equal(2, group!.Generation);
        Assert.Equal(lab.Secondary, group.PrimaryServerId);
        Assert.Equal("sql-s:1433", group.WriteEndpoint);
        Assert.Equal("Fenced", group.Members!.Single(m => m.ServerId == lab.Primary).Role);

        var old = Assert.Single(await lab.P.GetSyncAssignmentsAsync(default));
        Assert.Equal("Fenced", old.Role);
        Assert.Equal(2, old.Generation);
    }

    [Fact, Trait("Req", "RF108")]
    public async Task Fixed_sql_address_reaches_the_agent_and_its_state_comes_back()
    {
        using var lab = await LabAsync("Rota");
        var admin = await _f.RestClientAsync();
        var url = $"api/v1/sync-groups/{lab.Group.Id}/sql-routing";
        Assert.Empty((await lab.P.SyncSqlRoutesAsync([], default))!);

        var viewer = await UserAsync($"viewer-{Guid.NewGuid():N}@bim.test", "Viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync(url, new SqlRoutingRequest(14330, [lab.Primary]))).StatusCode);
        var put = await admin.PutAsJsonAsync(url, new SqlRoutingRequest(14330, [lab.Primary, lab.Secondary]));
        Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());

        var route = Assert.Single((await lab.P.SyncSqlRoutesAsync([], default))!);
        Assert.Equal((lab.Group.Id, 14330, "sql-p:1433", 1L), (route.GroupId, route.Port, route.Endpoint, route.Generation));
        Assert.Equal(["sql-p:1433", "sql-s:1433"], route.Candidates);
        for (var i = 0; i < 2; i++) // inclui e depois atualiza
            await lab.P.SyncSqlRoutesAsync([new SqlRouteStatus(route.GroupId, 14330, 1, route.Endpoint, true, null, 4 + i, ["sql-s:1433"])], default);

        var dto = (await admin.GetFromJsonAsync<SqlRoutingDto>(url))!;
        var primary = dto.Servers.Single(s => s.ServerId == lab.Primary);
        Assert.Equal(("Ready", 5), (primary.State, primary.ActiveConnections));
        Assert.Equal(["sql-s:1433"], primary.Unreachable);
        Assert.Equal("Offline", dto.Servers.Single(s => s.ServerId == lab.Secondary).State);
    }
}
