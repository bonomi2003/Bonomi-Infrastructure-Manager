using System.Text.Json;
using Bonomi.BIM.Agent.Sql;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Tests;

[Trait("Req", "RF074")]
public class PointInTimeCommandTests
{
    private static AgentCommandEnvelope Command(string payload) => new(Guid.NewGuid(), "PointInTimeRestore", payload, "k", DateTimeOffset.UtcNow.AddMinutes(5));

    private const string Payload = """
        {"database":"FiadoDigital","targetDatabase":"FiadoDigital_pit","stopAtUtc":"2026-12-10T09:15:00+00:00",
         "files":[{"fileName":"F_FULL.bak","type":"Full"},{"fileName":"F_LOG.trn","type":"TransactionLog"}]}
        """;

    [Fact]
    public async Task Passes_the_plan_to_the_restorer_and_returns_the_report()
    {
        PointInTimeRequest? asked = null;
        var handler = new PointInTimeCommandHandler((r, _) =>
        {
            asked = r;
            return Task.FromResult(new PointInTimeReport(true, null, r.TargetDatabase, 2, r.StopAtUtc, "OK", 42, 900));
        });

        var result = await handler.ExecuteAsync(Command(Payload), default);

        Assert.Equal("PointInTimeRestore", handler.CommandType);
        Assert.True(result.Succeeded);
        Assert.Equal(("FiadoDigital", "FiadoDigital_pit", 2), (asked!.Database, asked.TargetDatabase, asked.Files.Count));
        Assert.Equal(DateTimeOffset.Parse("2026-12-10T09:15:00Z"), asked.StopAtUtc);
        using var doc = JsonDocument.Parse(result.Result!);
        Assert.Equal("FiadoDigital_pit", doc.RootElement.GetProperty("targetDatabase").GetString());
        Assert.Equal(42, doc.RootElement.GetProperty("rows").GetInt64());
    }

    [Fact]
    public async Task Failure_is_a_failed_command()
    {
        var handler = new PointInTimeCommandHandler((r, _) => Task.FromResult(new PointInTimeReport(false, "Arquivo X não encontrado", r.TargetDatabase, 0, null, null, null, 5)));
        var result = await handler.ExecuteAsync(Command(Payload), default);
        Assert.False(result.Succeeded);
        Assert.Contains("não encontrado", result.Error);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("{}")]
    [InlineData("""{"database":"A","targetDatabase":"B","files":[]}""")]
    public async Task Invalid_payload_is_refused_without_running(string payload)
    {
        var ran = false;
        var handler = new PointInTimeCommandHandler((_, _) => { ran = true; return Task.FromResult<PointInTimeReport>(null!); });
        var result = await handler.ExecuteAsync(Command(payload), default);
        Assert.False(result.Succeeded);
        Assert.False(ran);
    }
}
