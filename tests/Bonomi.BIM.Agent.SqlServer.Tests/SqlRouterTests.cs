using System.Net;
using System.Net.Sockets;
using System.Text;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Sync;
using Grpc.Core;
using Microsoft.Data.SqlClient;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>Endereço SQL fixo (SDD §41), com sockets reais.</summary>
[Trait("Module", "MOD-08"), Trait("Req", "RF108")]
public sealed class SqlRouterTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bim-routes-{Guid.NewGuid():N}");
    private readonly Guid _group = Guid.NewGuid();
    private readonly int _port = FreePort();
    private readonly NamedServer _a = new("A"), _b = new("B");
    private readonly FakeGateway _bim = new();
    private readonly List<string> _log = [];
    private SqlRouter _sut = null!;

    public Task InitializeAsync() { _sut = NewRouter(); return Task.CompletedTask; }

    public async Task DisposeAsync()
    {
        await _sut.DisposeAsync();
        _a.Dispose();
        _b.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private SqlRouter NewRouter(Func<DateTimeOffset>? clock = null) => new(_dir, new TcpPrimaryProbe(TimeSpan.FromSeconds(1)), _log.Add, clock);

    private SqlRoute Route(NamedServer target, long generation = 1, params string[] candidates)
        => new(_group, _port, target.Endpoint, generation, candidates.Length > 0 ? candidates : [target.Endpoint]);

    private Task RunAsync(params SqlRoute[] routes) { _bim.Routes = routes; return _sut.RunOnceAsync(_bim, default); }

    [Fact]
    public async Task Forwards_the_fixed_port_to_the_primary_and_confirms_in_the_same_cycle()
    {
        await RunAsync(Route(_a));

        using var app = await ConnectAsync();
        Assert.Equal("A:oi", await AskAsync(app, "oi"));
        var confirmed = Assert.Single(_bim.Reports.Last());
        Assert.True(confirmed.Listening);
        Assert.Equal((_a.Endpoint, 1L, _port), (confirmed.Endpoint, confirmed.Generation, confirmed.Port));
        Assert.Empty(confirmed.Unreachable);
    }

    [Fact]
    public async Task Listens_only_on_loopback()
    {
        await RunAsync(Route(_a));
        Assert.Equal(IPAddress.Loopback, Assert.Single(_sut.ListeningOn).Address);
    }

    [Fact]
    public async Task A_new_primary_drops_the_open_connections_and_takes_the_new_ones()
    {
        await RunAsync(Route(_a));
        using var old = await ConnectAsync();
        await AskAsync(old, "oi");

        await RunAsync(Route(_b, generation: 2));

        Assert.True(await IsClosedAsync(old));
        using var app = await ConnectAsync();
        Assert.Equal("B:oi", await AskAsync(app, "oi"));
    }

    /// <summary>Conexão que a aplicação fechou não pode ficar aberta no SQL Server, senão as sessões se acumulam no primário.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connections_closed_by_the_application_are_closed_on_the_server_too(bool abort)
    {
        await RunAsync(Route(_a));
        var apps = await Task.WhenAll(Enumerable.Range(0, 60).Select(async _ => { var c = await ConnectAsync(); await AskAsync(c, "oi"); return c; }));
        Assert.Equal(60, _a.Open);

        foreach (var c in apps)
        {
            if (abort) c.LingerState = new LingerOption(true, 0); // RST, como um processo morto
            c.Dispose();
        }

        for (var i = 0; i < 100 && _a.Open > 0; i++) await Task.Delay(50);
        Assert.Equal(0, _a.Open);
        await _sut.RunOnceAsync(_bim, default);
        Assert.Equal(0, _bim.Reports.Last().Single().ActiveConnections);
    }

    [Fact]
    public async Task A_new_generation_with_the_same_target_keeps_the_connections()
    {
        await RunAsync(Route(_a));
        using var app = await ConnectAsync();
        await AskAsync(app, "um");

        await RunAsync(Route(_a, generation: 2));

        Assert.Equal("A:dois", await AskAsync(app, "dois"));
        Assert.Equal(2, _bim.Reports.Last().Single().Generation);
    }

    [Fact]
    public async Task An_older_generation_is_ignored()
    {
        await RunAsync(Route(_b, generation: 5));
        await RunAsync(Route(_a, generation: 4));

        using var app = await ConnectAsync();
        Assert.Equal("B:oi", await AskAsync(app, "oi"));
    }

    [Fact, Trait("Req", "RF098")]
    public async Task After_a_restart_the_last_route_works_before_and_without_the_bim()
    {
        await RunAsync(Route(_a));
        await _sut.DisposeAsync();

        _sut = NewRouter();
        await _sut.StartAsync(default);
        using (var app = await ConnectAsync()) Assert.Equal("A:oi", await AskAsync(app, "oi"));

        _bim.Error = new RpcException(new Status(StatusCode.Unavailable, "fora"));
        await _sut.RunOnceAsync(_bim, default);
        await _sut.RunOnceAsync(null, default);
        using var again = await ConnectAsync();
        Assert.Equal("A:oi", await AskAsync(again, "oi"));
    }

    [Fact]
    public async Task A_bim_without_this_feature_does_not_close_the_route()
    {
        await RunAsync(Route(_a));
        _bim.Routes = null;
        await _sut.RunOnceAsync(_bim, default);
        using var app = await ConnectAsync();
        Assert.Equal("A:oi", await AskAsync(app, "oi"));
    }

    [Fact]
    public async Task A_route_removed_by_the_bim_closes_the_port_for_good()
    {
        await RunAsync(Route(_a));
        await RunAsync();
        await Assert.ThrowsAnyAsync<SocketException>(ConnectAsync);

        await _sut.DisposeAsync();
        _sut = NewRouter();
        await _sut.StartAsync(default);
        await Assert.ThrowsAnyAsync<SocketException>(ConnectAsync);
    }

    [Fact]
    public async Task A_busy_port_is_reported_and_retried()
    {
        var other = new TcpListener(IPAddress.Loopback, _port);
        other.Start();
        await RunAsync(Route(_a));
        var status = _bim.Reports.Last().Single();
        Assert.False(status.Listening);
        Assert.Contains(_port.ToString(), status.Error);

        other.Stop();
        await _sut.RunOnceAsync(null, default); // mesmo com o BIM fora
        using var app = await ConnectAsync();
        Assert.Equal("A:oi", await AskAsync(app, "oi"));
    }

    [Fact]
    public async Task A_dead_target_closes_the_client_quickly_and_shows_in_the_status()
    {
        var dead = $"127.0.0.1:{FreePort()}";
        await RunAsync(new SqlRoute(_group, _port, dead, 1, [_a.Endpoint, dead]));

        using var app = await ConnectAsync();
        Assert.True(await IsClosedAsync(app));
        await _sut.RunOnceAsync(_bim, default);
        var status = _bim.Reports.Last().Single();
        Assert.True(status.Listening);
        Assert.Contains(dead, status.Error);
        Assert.Equal([dead], status.Unreachable);
    }

    [Fact]
    public async Task Candidates_are_tested_again_after_the_interval()
    {
        var now = DateTimeOffset.UtcNow;
        await _sut.DisposeAsync();
        _sut = NewRouter(() => now);
        await RunAsync(Route(_a, 1, _a.Endpoint, _b.Endpoint));
        Assert.Empty(_bim.Reports.Last().Single().Unreachable);

        _b.Dispose();
        await _sut.RunOnceAsync(_bim, default);
        Assert.Empty(_bim.Reports.Last().Single().Unreachable);
        now += SqlRouter.CandidateInterval;
        await _sut.RunOnceAsync(_bim, default);
        Assert.Equal([_b.Endpoint], _bim.Reports.Last().Single().Unreachable);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; } finally { l.Stop(); }
    }

    private async Task<TcpClient> ConnectAsync()
    {
        var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, _port);
        return c;
    }

    private static async Task<string> AskAsync(TcpClient c, string text)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await c.GetStream().WriteAsync(Encoding.UTF8.GetBytes(text + "\n"), cts.Token);
        var buffer = new byte[200];
        var n = 0;
        while (n == 0 || buffer[n - 1] != '\n')
        {
            var read = await c.GetStream().ReadAsync(buffer.AsMemory(n), cts.Token);
            if (read == 0) throw new IOException("conexão fechada");
            n += read;
        }
        return Encoding.UTF8.GetString(buffer, 0, n - 1);
    }

    private static async Task<bool> IsClosedAsync(TcpClient c)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { return await c.GetStream().ReadAsync(new byte[1], cts.Token) == 0; }
        catch (IOException) { return true; }
    }

    private sealed class FakeGateway : ISqlRouteGateway
    {
        public IReadOnlyList<SqlRoute>? Routes { get; set; } = [];
        public Exception? Error { get; set; }
        public List<IReadOnlyList<SqlRouteStatus>> Reports { get; } = [];
        public Task<IReadOnlyList<SqlRoute>?> SyncSqlRoutesAsync(IReadOnlyList<SqlRouteStatus> statuses, CancellationToken ct)
        {
            if (Error is not null) throw Error;
            Reports.Add(statuses);
            return Task.FromResult(Routes);
        }
    }

    /// <summary>"SQL Server" de mentira: responde cada linha com o próprio nome.</summary>
    private sealed class NamedServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _open;
        public string Endpoint { get; }
        public int Open => Volatile.Read(ref _open);

        public NamedServer(string name)
        {
            _listener.Start();
            Endpoint = $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient c;
                    try { c = await _listener.AcceptTcpClientAsync(); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { return; }
                    _ = Task.Run(async () =>
                    {
                        using var _ = c;
                        Interlocked.Increment(ref _open);
                        try
                        {
                            using var r = new StreamReader(c.GetStream());
                            while (await r.ReadLineAsync() is { } line) await c.GetStream().WriteAsync(Encoding.UTF8.GetBytes($"{name}:{line}\n"));
                        }
                        catch (IOException) { }
                        finally { Interlocked.Decrement(ref _open); }
                    });
                }
            });
        }

        public void Dispose() => _listener.Stop();
    }
}

/// <summary>O mesmo com o SQL Server de verdade e o pool do SqlClient.</summary>
[Trait("Module", "MOD-08"), Trait("Req", "RF108")]
public sealed class SqlRouterSqlTests(SqlServerFixture sql) : IClassFixture<SqlServerFixture>
{
    [Fact]
    public async Task SqlClient_works_through_the_fixed_address_and_recovers_after_the_switch()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"bim-routes-{Guid.NewGuid():N}");
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var source = new SqlConnectionStringBuilder(sql.ConnectionString).DataSource.Replace("tcp:", "").Replace(',', ':');
        var other = source.StartsWith("127.0.0.1") ? source.Replace("127.0.0.1", "localhost") : "127.0.0.1" + source[source.LastIndexOf(':')..];
        var fixedAddress = new SqlConnectionStringBuilder(sql.ConnectionString) { DataSource = $"127.0.0.1,{port}", ConnectRetryCount = 0 }.ConnectionString;
        var gateway = new OneRoute();
        await using var router = new SqlRouter(dir, new TcpPrimaryProbe());
        var group = Guid.NewGuid();

        gateway.Route = new SqlRoute(group, port, source, 1, [source]);
        await router.RunOnceAsync(gateway, default);
        await using var open = new SqlConnection(fixedAddress);
        await open.OpenAsync();
        Assert.Equal(1_000_000, await LengthAsync(open));

        // Troca: a conexão aberta cai, e o pool abre outra pelo destino novo sem mudar a string.
        gateway.Route = new SqlRoute(group, port, other, 2, [source, other]);
        await router.RunOnceAsync(gateway, default);
        await Assert.ThrowsAsync<SqlException>(() => LengthAsync(open));
        await open.CloseAsync();
        await using var again = new SqlConnection(fixedAddress);
        await again.OpenAsync();
        Assert.Equal(1_000_000, await LengthAsync(again));
        SqlConnection.ClearAllPools();
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Sessions_end_in_sql_server_when_the_application_closes_the_connection()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"bim-routes-{Guid.NewGuid():N}");
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var source = new SqlConnectionStringBuilder(sql.ConnectionString).DataSource.Replace("tcp:", "").Replace(',', ':');
        var app = $"site-{Guid.NewGuid():N}";
        var fixedAddress = new SqlConnectionStringBuilder(sql.ConnectionString) { DataSource = $"127.0.0.1,{port}", ApplicationName = app, Pooling = false }.ConnectionString;
        await using var router = new SqlRouter(dir, new TcpPrimaryProbe());
        await router.RunOnceAsync(new OneRoute { Route = new SqlRoute(Guid.NewGuid(), port, source, 1, [source]) }, default);
        await using var direct = new SqlConnection(sql.ConnectionString);
        await direct.OpenAsync();
        async Task<int> SessionsAsync()
        {
            await using var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE program_name = @app", direct);
            cmd.Parameters.AddWithValue("@app", app);
            return (int)(await cmd.ExecuteScalarAsync())!;
        }

        var connections = Enumerable.Range(0, 30).Select(_ => new SqlConnection(fixedAddress)).ToList();
        foreach (var c in connections) await c.OpenAsync();
        Assert.Equal(30, await SessionsAsync());

        foreach (var c in connections) await c.DisposeAsync();
        for (var i = 0; i < 100 && await SessionsAsync() > 0; i++) await Task.Delay(50);
        Assert.Equal(0, await SessionsAsync());
        Directory.Delete(dir, true);
    }

    private static async Task<int> LengthAsync(SqlConnection c)
    {
        await using var cmd = new SqlCommand("SELECT REPLICATE(CAST('x' AS varchar(max)), 1000000)", c);
        return ((string)(await cmd.ExecuteScalarAsync())!).Length;
    }

    private sealed class OneRoute : ISqlRouteGateway
    {
        public SqlRoute Route { get; set; } = null!;
        public Task<IReadOnlyList<SqlRoute>?> SyncSqlRoutesAsync(IReadOnlyList<SqlRouteStatus> statuses, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SqlRoute>?>([Route]);
    }
}
