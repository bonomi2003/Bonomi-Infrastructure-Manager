using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Tests;

public class CommandDispatcherTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class EchoHandler : IAgentCommandHandler
    {
        public string CommandType => "CollectInventory";
        public int Calls { get; private set; }
        public Task<AgentCommandResult> ExecuteAsync(AgentCommandEnvelope command, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(AgentCommandResult.Success(command.Id, "{}"));
        }
    }

    private static AgentCommandEnvelope Cmd(string type, string key = "k", int expiresInSeconds = 60)
        => new(Guid.NewGuid(), type, "{}", key, Now.AddSeconds(expiresInSeconds));

    [Fact, Trait("Req", "RF028")]
    public async Task Dispatches_to_registered_handler()
    {
        var h = new EchoHandler();
        var d = new CommandDispatcher(new[] { h }, () => Now);
        var r = await d.DispatchAsync(Cmd("CollectInventory"), default);
        Assert.True(r.Succeeded);
        Assert.Equal(1, h.Calls);
    }

    [Fact, Trait("Req", "RNF023")]
    public async Task Unknown_command_type_is_rejected()
    {
        var d = new CommandDispatcher(new[] { new EchoHandler() }, () => Now);
        var r = await d.DispatchAsync(Cmd("bash -c rm -rf /"), default);
        Assert.False(r.Succeeded);
        Assert.Contains("não suportado", r.Error);
    }

    [Fact]
    public async Task Expired_command_is_not_executed()
    {
        var h = new EchoHandler();
        var d = new CommandDispatcher(new[] { h }, () => Now);
        var r = await d.DispatchAsync(Cmd("CollectInventory", expiresInSeconds: -1), default);
        Assert.False(r.Succeeded);
        Assert.Equal(0, h.Calls);
    }

    [Fact, Trait("Req", "CT021")]
    public async Task Same_idempotency_key_executes_once()
    {
        var h = new EchoHandler();
        var d = new CommandDispatcher(new[] { h }, () => Now);
        await d.DispatchAsync(Cmd("CollectInventory", "same"), default);
        var second = await d.DispatchAsync(Cmd("CollectInventory", "same"), default);
        Assert.True(second.Succeeded);
        Assert.Equal(1, h.Calls);
    }
}
