using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Failover;

namespace Bonomi.BIM.UnitTests.Failover;

/// <summary>Endereço SQL fixo (SDD §41, D91).</summary>
[Trait("Module", "MOD-08"), Trait("Req", "RF108")]
public class SqlRoutingDomainTests
{
    private readonly FailoverTestData _d = new();
    private static DateTimeOffset Now => FailoverTestData.Now;

    private void Endpoints(string sql01 = "10.8.0.11:1433", string sql02 = "10.8.0.12:1433") => _d.Group.ConfigureFailover(
        new Dictionary<Guid, string> { [_d.Sql01] = sql01, [_d.Sql02] = sql02 }, [], Now);

    [Fact]
    public void Turns_on_for_the_chosen_servers_and_off_with_an_empty_list()
    {
        Endpoints();
        _d.Group.ConfigureSqlRouting(14330, [_d.Sql01, _d.Sql02, _d.Sql01], Now);
        Assert.True(_d.Group.HasSqlRouting);
        Assert.Equal(14330, _d.Group.SqlRoutingPort);
        Assert.Equal([_d.Sql01, _d.Sql02], _d.Group.SqlRoutingServerIds);

        _d.Group.ConfigureSqlRouting(14330, [], Now);
        Assert.False(_d.Group.HasSqlRouting);
    }

    [Theory]
    [InlineData(1023)]
    [InlineData(65536)]
    public void Refuses_a_port_out_of_range(int port)
    {
        Endpoints();
        Assert.Throws<DomainException>(() => _d.Group.ConfigureSqlRouting(port, [_d.Sql01], Now));
    }

    [Fact]
    public void Requires_the_sql_endpoint_of_every_member()
        => Assert.Contains("endpoint SQL", Assert.Throws<DomainException>(() => _d.Group.ConfigureSqlRouting(14330, [_d.Sql01], Now)).Message);

    [Theory]
    [InlineData("localhost:1433")]
    [InlineData("127.0.0.1:1433")]
    [InlineData("10.8.0.12:14330")]
    public void Refuses_endpoints_that_would_loop_or_only_work_locally(string endpoint)
    {
        Endpoints(sql02: endpoint);
        Assert.Throws<DomainException>(() => _d.Group.ConfigureSqlRouting(14330, [_d.Sql01], Now));
        Endpoints();
        _d.Group.ConfigureSqlRouting(14330, [_d.Sql01], Now);
        Assert.Throws<DomainException>(() => Endpoints(sql02: endpoint)); // nem depois de ligado
        Assert.Equal("10.8.0.12:1433", _d.Group.MemberFor(_d.Sql02)!.SqlEndpoint);
    }

    [Fact]
    public void A_group_in_use_by_applications_cannot_be_removed()
    {
        Endpoints();
        _d.Group.ConfigureSqlRouting(14330, [_d.Sql01], Now);
        Assert.Throws<DomainException>(() => _d.Group.Remove("limpeza", Now));
        _d.Group.ConfigureSqlRouting(14330, [], Now);
        _d.Group.Remove("limpeza", Now);
        Assert.True(_d.Group.IsRemoved);
    }

    [Fact]
    public void Evaluates_the_state_of_each_server()
    {
        Endpoints();
        var g = _d.Group;
        g.ConfigureSqlRouting(14330, [_d.Sql01], Now);
        SqlRouteState State(long generation, string endpoint, bool listening)
        {
            var s = SqlRouteState.Create(g.Id, _d.Sql01, Now);
            s.Apply(generation, 14330, endpoint, listening, null, 3, [], Now);
            return s;
        }

        Assert.Equal(SqlRouteHealth.Ready, SqlRouteState.Evaluate(g, State(g.Generation, "10.8.0.11:1433", true), Now));
        Assert.Equal(SqlRouteHealth.Waiting, SqlRouteState.Evaluate(g, State(g.Generation - 1, "10.8.0.11:1433", true), Now));
        Assert.Equal(SqlRouteHealth.Waiting, SqlRouteState.Evaluate(g, State(g.Generation, "10.8.0.12:1433", true), Now));
        Assert.Equal(SqlRouteHealth.Failed, SqlRouteState.Evaluate(g, State(g.Generation, "10.8.0.11:1433", false), Now));
        Assert.Equal(SqlRouteHealth.Offline, SqlRouteState.Evaluate(g, null, Now));
        Assert.Equal(SqlRouteHealth.Offline, SqlRouteState.Evaluate(g, State(g.Generation, "10.8.0.11:1433", true), Now.AddSeconds(31)));
    }
}
