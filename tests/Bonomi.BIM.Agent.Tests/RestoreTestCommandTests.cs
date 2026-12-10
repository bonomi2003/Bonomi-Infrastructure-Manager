using System.Text.Json;
using Bonomi.BIM.Agent.Sql;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Tests;

[Trait("Req", "CT019")]
public class RestoreTestCommandTests
{
    private static AgentCommandEnvelope Command(string payload) => new(Guid.NewGuid(), "RestoreTest", payload, "k", DateTimeOffset.UtcNow.AddMinutes(5));

    [Fact]
    public async Task Runs_the_test_and_returns_the_report_as_json()
    {
        string? asked = null;
        var handler = new RestoreTestCommandHandler((db, _) =>
        {
            asked = db;
            return Task.FromResult(new RestoreTestReport(db, true, null, "LabDb_FULL.bak", 3, DateTimeOffset.Parse("2026-12-10T10:00:00Z"), "OK", 42, 1500));
        });
        var cmd = Command("""{"database":"LabDb"}""");

        var r = await handler.ExecuteAsync(cmd, default);

        Assert.Equal("RestoreTest", handler.CommandType);
        Assert.Equal("LabDb", asked);
        Assert.True(r.Succeeded);
        using var doc = JsonDocument.Parse(r.Result!);
        Assert.Equal(3, doc.RootElement.GetProperty("logsApplied").GetInt32());
        Assert.Equal("OK", doc.RootElement.GetProperty("checkDb").GetString());
        Assert.True(r.Result!.Length <= 1000);
    }

    [Fact]
    public async Task Failed_test_is_a_failed_command_with_the_report()
    {
        var handler = new RestoreTestCommandHandler((db, _) => Task.FromResult(
            new RestoreTestReport(db, false, "Nenhum backup completo disponível para o teste.", null, 0, null, null, null, 10)));
        var r = await handler.ExecuteAsync(Command("""{"database":"LabDb"}"""), default);
        Assert.False(r.Succeeded);
        Assert.Contains("backup completo", r.Error);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("nope")]
    [InlineData("""{"database":""}""")]
    public async Task Rejects_invalid_payload_without_running(string payload)
    {
        var ran = false;
        var handler = new RestoreTestCommandHandler((db, _) => { ran = true; return Task.FromResult<RestoreTestReport>(null!); });
        var r = await handler.ExecuteAsync(Command(payload), default);
        Assert.False(r.Succeeded);
        Assert.False(ran);
    }
}
