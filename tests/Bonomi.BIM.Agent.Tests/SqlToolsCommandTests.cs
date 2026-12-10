using System.Text.Json;
using Bonomi.BIM.Agent.Sql;
using Bonomi.BIM.Agent.SqlServer;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Tests;

/// <summary>Comandos SqlDiagnostics, SetDatabaseOption e CreateDatabase (SDD §25).</summary>
public sealed class SqlToolsCommandTests
{
    private sealed class FakeTools : ISqlDatabaseTools
    {
        public List<string> Calls { get; } = [];
        public Task<IReadOnlyList<QueryStat>> QueriesAsync(string orderBy, CancellationToken ct)
        {
            Calls.Add("queries:" + orderBy);
            return Task.FromResult<IReadOnlyList<QueryStat>>([new QueryStat("SELECT 1", "LabDb", 3, 30, 40, 50, 10, 13.3, 16.7, null)]);
        }
        public Task<IReadOnlyList<BlockingSession>> BlockingAsync(CancellationToken ct)
        {
            Calls.Add("blocking");
            return Task.FromResult<IReadOnlyList<BlockingSession>>([new BlockingSession(53, 0, true, "sa", "h", "p", "LabDb", null, 0, "sleeping", "UPDATE")]);
        }
        public Task<IReadOnlyList<DeadlockReport>> DeadlocksAsync(CancellationToken ct)
        {
            Calls.Add("deadlocks");
            return Task.FromResult<IReadOnlyList<DeadlockReport>>([new DeadlockReport(DateTimeOffset.UnixEpoch, [new DeadlockProcess("p1", true, "LabDb", "sa", "h", "UPDATE")])]);
        }
        public Task<IReadOnlyList<string>> FixOptionsAsync(string database, CancellationToken ct)
        {
            Calls.Add("fix:" + database);
            return Task.FromResult<IReadOnlyList<string>>(["AUTO_CLOSE OFF"]);
        }
        public Task<string> CreateAsync(string name, string recoveryModel, string? collation, CancellationToken ct)
        {
            Calls.Add($"create:{name}:{recoveryModel}:{collation}");
            if (name == "existe") throw new SqlToolException("O banco existe já existe.");
            return Task.FromResult("Banco criado.");
        }
    }

    private static AgentCommandEnvelope Command(string type, object payload)
        => new(Guid.NewGuid(), type, JsonSerializer.Serialize(payload), Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddMinutes(5));

    private static IAgentCommandHandlerLookup Handlers(FakeTools tools) => new(SqlToolsCommandHandler.All(tools));

    private sealed class IAgentCommandHandlerLookup(IReadOnlyList<Bonomi.BIM.Agent.Commands.IAgentCommandHandler> all)
    {
        public Bonomi.BIM.Agent.Commands.IAgentCommandHandler this[string type] => all.Single(h => h.CommandType == type);
    }

    [Theory]
    [InlineData("queries", "reads", "queries:reads", "queries")]
    [InlineData("blocking", null, "blocking", "sessions")]
    [InlineData("deadlocks", null, "deadlocks", "deadlocks")]
    public async Task Diagnostics_runs_the_requested_kind(string kind, string? orderBy, string call, string property)
    {
        var tools = new FakeTools();
        var r = await Handlers(tools)["SqlDiagnostics"].ExecuteAsync(Command("SqlDiagnostics", new { kind, orderBy }), default);

        Assert.True(r.Succeeded, r.Error);
        Assert.Equal([call], tools.Calls);
        using var doc = JsonDocument.Parse(r.Result!);
        Assert.Equal(kind, doc.RootElement.GetProperty("kind").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty(property).GetArrayLength());
    }

    [Fact]
    public async Task Unknown_kind_and_bad_payload_fail_without_touching_sql()
    {
        var tools = new FakeTools();
        var h = Handlers(tools)["SqlDiagnostics"];
        Assert.False((await h.ExecuteAsync(Command("SqlDiagnostics", new { kind = "drop" }), default)).Succeeded);
        Assert.False((await h.ExecuteAsync(new AgentCommandEnvelope(Guid.NewGuid(), "SqlDiagnostics", "{", "k", DateTimeOffset.UtcNow), default)).Succeeded);
        Assert.Empty(tools.Calls);
    }

    [Fact]
    public async Task Fix_options_applies_only_the_safe_values()
    {
        var tools = new FakeTools();
        var h = Handlers(tools)["SetDatabaseOption"];

        var ok = await h.ExecuteAsync(Command("SetDatabaseOption", new { database = "LabDb", autoClose = false, autoShrink = false, pageVerify = "CHECKSUM" }), default);
        var unsafeAsk = await h.ExecuteAsync(Command("SetDatabaseOption", new { database = "LabDb", autoClose = true }), default);
        var noDb = await h.ExecuteAsync(Command("SetDatabaseOption", new { autoClose = false }), default);

        Assert.True(ok.Succeeded, ok.Error);
        Assert.Contains("AUTO_CLOSE OFF", ok.Result);
        Assert.False(unsafeAsk.Succeeded);
        Assert.False(noDb.Succeeded);
        Assert.Equal(["fix:LabDb"], tools.Calls);
    }

    [Fact]
    public async Task Create_passes_the_spec_and_reports_refusals()
    {
        var tools = new FakeTools();
        var h = Handlers(tools)["CreateDatabase"];

        var ok = await h.ExecuteAsync(Command("CreateDatabase", new { name = "Novo", recoveryModel = "SIMPLE", collation = "Latin1_General_CI_AI" }), default);
        var refused = await h.ExecuteAsync(Command("CreateDatabase", new { name = "existe", recoveryModel = "FULL" }), default);

        Assert.True(ok.Succeeded, ok.Error);
        Assert.False(refused.Succeeded);
        Assert.Contains("já existe", refused.Error);
        Assert.Equal(["create:Novo:SIMPLE:Latin1_General_CI_AI", "create:existe:FULL:"], tools.Calls);
    }
}
