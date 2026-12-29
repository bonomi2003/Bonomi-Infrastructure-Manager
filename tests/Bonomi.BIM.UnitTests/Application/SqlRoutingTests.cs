using Bonomi.BIM.Application.Sync;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Contracts.Failover;
using Bonomi.BIM.Contracts.Sync;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;

namespace Bonomi.BIM.UnitTests.Application;

/// <summary>Endereço SQL fixo no gerenciador (SDD §41): configuração, conferência antes da troca e confirmação durante.</summary>
public partial class FailoverServiceTests
{
    private const int Port = 14330;
    private SqlRoutingService Routing => new(_servers, _sync, _audit, _clock, _notifier);

    private async Task RoutingOnAsync()
    {
        await SetupAsync();
        await Routing.ConfigureAsync(_group.Id, new SqlRoutingRequest(Port, [_sql01.ServerId, _sql02.ServerId]), Dba, default);
    }

    /// <summary>O agente aplica a rota recebida e confirma, como o SqlRouter.</summary>
    private async Task<SqlRoute> AgentRoutesAsync(Node n, bool listening = true, params string[] unreachable)
    {
        var route = (await Routing.SyncAsync(n.AgentId, n.Thumb, [], default)).Single();
        await Routing.SyncAsync(n.AgentId, n.Thumb,
            [new SqlRouteStatus(route.GroupId, route.Port, route.Generation, route.Endpoint, listening, listening ? null : "porta ocupada", 2, unreachable)], default);
        return route;
    }

    private CreateFailoverRequest Planned() => new(_group.Id, _sql02.ServerId, true, null, null, "/ship/sql01");

    [Fact, Trait("Req", "RF108")]
    public async Task Routing_gives_each_chosen_server_the_current_primary()
    {
        await RoutingOnAsync();
        var route = Assert.Single(await Routing.SyncAsync(_sql02.AgentId, _sql02.Thumb, [], default));
        Assert.Equal((_group.Id, Port, "sql01:1433", 1L), (route.GroupId, route.Port, route.Endpoint, route.Generation));
        Assert.Equal(["sql01:1433", "sql02:1433"], route.Candidates);
        Assert.Empty(await Routing.SyncAsync(_witness.AgentId, _witness.Thumb, [], default));
        Assert.Contains(_audit.Entries, e => e.Action == "sync.sql-routing");
    }

    [Fact, Trait("Req", "RF108")]
    public async Task Routing_shows_the_state_of_each_server()
    {
        await RoutingOnAsync();
        await AgentRoutesAsync(_sql01, true, "sql02:1433");
        var dto = await Routing.GetAsync(_group.Id, default);
        Assert.Equal(Port, dto.Port);
        var s1 = dto.Servers.Single(s => s.ServerId == _sql01.ServerId);
        Assert.Equal(("SQL-01", "Ready", 2), (s1.ServerName, s1.State, s1.ActiveConnections));
        Assert.Equal(["sql02:1433"], s1.Unreachable);
        Assert.Equal("Offline", dto.Servers.Single(s => s.ServerId == _sql02.ServerId).State);
    }

    [Fact, Trait("Req", "RF108")]
    public async Task Routing_ignores_reports_from_servers_outside_the_configuration()
    {
        await RoutingOnAsync();
        await Routing.SyncAsync(_witness.AgentId, _witness.Thumb, [new SqlRouteStatus(_group.Id, Port, 1, "sql01:1433", true, null, 0, [])], default);
        Assert.Empty(_sync.RouteStates);
    }

    [Fact, Trait("Req", "RF108")]
    public async Task Routing_refuses_a_server_without_agent_and_a_port_taken_by_another_group()
    {
        await RoutingOnAsync();
        await Assert.ThrowsAsync<DomainException>(() => Routing.ConfigureAsync(_group.Id, new SqlRoutingRequest(Port, [Guid.NewGuid()]), Dba, default));

        await _databases.ReportDatabasesAsync(_sql01.AgentId, _sql01.Thumb, [Db("LabDb"), Db("Outro")], default);
        var other = await _syncService.CreateGroupAsync(new CreateSyncGroupRequest("Outro", _sql01.ServerId, ["Outro"],
            [new SyncSecondaryRequest(_sql02.ServerId, "/ship/outro")], 10), Dba, default);
        await _sut.ConfigureAsync(other.Id, new FailoverSettingsRequest(
            [new MemberEndpointRequest(_sql01.ServerId, "sql01:1433"), new MemberEndpointRequest(_sql02.ServerId, "sql02:1433")], []), Dba, default);
        await Assert.ThrowsAsync<ConflictException>(() => Routing.ConfigureAsync(other.Id, new SqlRoutingRequest(Port, [_sql02.ServerId]), Dba, default));
        await Routing.ConfigureAsync(other.Id, new SqlRoutingRequest(14331, [_sql02.ServerId]), Dba, default);
        Assert.Equal(2, (await Routing.SyncAsync(_sql02.AgentId, _sql02.Thumb, [], default)).Count);
    }

    [Fact, Trait("Req", "RF108")]
    public async Task A_planned_switch_requires_every_online_application_server_ready_and_reaching_the_target()
    {
        await RoutingOnAsync();
        async Task<bool> AllowedAsync() => (await _sut.ValidateAsync(new ValidateFailoverRequest(_group.Id, _sql02.ServerId, true), default)).Allowed;

        Assert.False(await AllowedAsync()); // ninguém confirmou
        await AgentRoutesAsync(_sql01);
        await AgentRoutesAsync(_sql02, listening: false);
        Assert.False(await AllowedAsync());
        await AgentRoutesAsync(_sql01, true, "sql02:1433"); // firewall fechado para o alvo
        await AgentRoutesAsync(_sql02);
        var v = await _sut.ValidateAsync(new ValidateFailoverRequest(_group.Id, _sql02.ServerId, true), default);
        Assert.False(v.Allowed);
        Assert.Contains(v.Reasons, r => r.Contains("endereço SQL fixo"));
        await AgentRoutesAsync(_sql01);
        Assert.True(await AllowedAsync());
    }

    [Fact, Trait("Req", "RF108")]
    public async Task An_unplanned_failover_does_not_wait_for_a_route_to_be_ready_beforehand()
    {
        await RoutingOnAsync();
        await PrimaryDownAsync();
        Assert.True((await _sut.ValidateAsync(new ValidateFailoverRequest(_group.Id, _sql02.ServerId), default)).Allowed);
    }

    private async Task<FailoverDto> PromotedAsync()
    {
        await PrimaryDownAsync();
        var op = await ApprovedAndRunningAsync(Unplanned());
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.RestoreLog), "{\"LabDb\":{\"lsn\":\"950\",\"recoveryPoint\":\"2026-12-09T11:59:35+00:00\"}}");
        await _sut.AdvanceAsync(op.Id, default);
        Finish(Command(AgentCommandType.PromoteReplica));
        await _sut.AdvanceAsync(op.Id, default);
        return (await _sut.GetAsync(op.Id, default))!;
    }

    [Fact, Trait("Req", "RF108")]
    public async Task The_switch_waits_until_the_online_servers_confirm_the_new_primary()
    {
        await RoutingOnAsync();
        await AgentRoutesAsync(_sql01);
        await AgentRoutesAsync(_sql02);
        var op = await PromotedAsync();
        Assert.Equal(("Running", "UpdateRouting"), (op.Status, op.NextStep));

        var route = await AgentRoutesAsync(_sql02);
        Assert.Equal(("sql02:1433", 2L), (route.Endpoint, route.Generation));
        await _sut.AdvanceAsync(op.Id, default);
        Assert.Equal("UpdateRouting", (await _sut.GetAsync(op.Id, default))!.NextStep); // falta o SQL-01

        // O SQL-01 morreu de vez: passa a contar como fora do ar e não segura a troca.
        _clock.UtcNow = Now.AddSeconds(40);
        Heartbeat(_sql02);
        await AgentRoutesAsync(_sql02);
        await _sut.AdvanceAsync(op.Id, default);
        var step = (await _sut.GetAsync(op.Id, default))!.Steps.Single(s => s.Type == "UpdateRouting");
        Assert.Equal("Completed", step.Status);
        Assert.Contains("SQL-02", step.Detail);
        Assert.Contains("fora do ar: SQL-01", step.Detail);
    }

    [Fact, Trait("Req", "RF108")]
    public async Task An_online_server_that_never_confirms_blocks_the_operation_and_it_can_be_resumed()
    {
        await RoutingOnAsync();
        var op = await PromotedAsync();
        _clock.UtcNow = Now.AddSeconds(61);
        Heartbeat(_sql01, _sql02);
        await AgentRoutesAsync(_sql02);
        await _sut.AdvanceAsync(op.Id, default);
        var blocked = (await _sut.GetAsync(op.Id, default))!;
        Assert.Equal("Blocked", blocked.Status);
        Assert.Contains("SQL-01", blocked.Steps.Single(s => s.Type == "UpdateRouting").Error);

        await AgentRoutesAsync(_sql01);
        await _sut.ResumeAsync(op.Id, Dba, default);
        await _sut.AdvanceAsync(op.Id, default);
        Assert.Equal("ValidateApplication", (await _sut.GetAsync(op.Id, default))!.NextStep);
    }

    [Fact, Trait("Req", "RF108")]
    public async Task A_secondary_added_later_without_sql_endpoint_cannot_be_the_target()
    {
        await RoutingOnAsync();
        var third = await AgentAsync("SQL-03");
        await _syncService.AddSecondaryAsync(_group.Id, new SyncSecondaryRequest(third.ServerId, "/ship/sql03"), Dba, default);
        Heartbeat(third);
        var v = await _sut.ValidateAsync(new ValidateFailoverRequest(_group.Id, third.ServerId), default);
        Assert.Contains(v.Reasons, r => r.Contains("endpoint SQL"));
    }
}
