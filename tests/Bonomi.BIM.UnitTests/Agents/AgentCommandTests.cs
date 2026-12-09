using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;

namespace Bonomi.BIM.UnitTests.Agents;

public class AgentCommandTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static AgentCommand New(AgentCommandType type = AgentCommandType.CollectInventory, Guid? approval = null, string key = "k1")
        => AgentCommand.Create(Guid.NewGuid(), type, "{}", key, Guid.NewGuid(), Now, TimeSpan.FromMinutes(5), approval);

    [Fact]
    public void New_command_is_pending()
        => Assert.Equal(AgentCommandStatus.Pending, New().Status);

    [Fact, Trait("Req", "RF103")]
    public void Critical_commands_require_approval()
    {
        Assert.True(AgentCommandType.PromoteReplica.IsCritical());
        Assert.Throws<DomainException>(() => New(AgentCommandType.PromoteReplica));
        Assert.Equal(AgentCommandStatus.Pending, New(AgentCommandType.PromoteReplica, approval: Guid.NewGuid()).Status);
    }

    [Fact]
    public void Idempotency_key_is_required()
        => Assert.Throws<DomainException>(() => New(key: " "));

    [Fact]
    public void Happy_path_transitions()
    {
        var c = New();
        c.MarkDispatched(Now);
        c.MarkRunning(Now);
        c.Complete("{\"ok\":true}", Now.AddSeconds(3));
        Assert.Equal(AgentCommandStatus.Succeeded, c.Status);
        Assert.Equal(Now.AddSeconds(3), c.FinishedAt);
    }

    [Fact]
    public void Invalid_transition_throws()
    {
        var c = New();
        Assert.Throws<DomainException>(() => c.Complete("{}", Now));
    }

    [Fact]
    public void Expired_command_cannot_be_dispatched()
    {
        var c = New();
        Assert.Throws<DomainException>(() => c.MarkDispatched(Now.AddMinutes(6)));
        Assert.Equal(AgentCommandStatus.Expired, c.Status);
    }

    [Fact, Trait("Req", "CT021")]
    public void Command_queue_deduplicates_by_idempotency_key()
    {
        var queue = new AgentCommandQueue();
        var agent = Guid.NewGuid();
        var a = queue.Enqueue(AgentCommand.Create(agent, AgentCommandType.RestartContainer, "{}", "restart-api-1", Guid.NewGuid(), Now, TimeSpan.FromMinutes(5)));
        var b = queue.Enqueue(AgentCommand.Create(agent, AgentCommandType.RestartContainer, "{}", "restart-api-1", Guid.NewGuid(), Now, TimeSpan.FromMinutes(5)));

        Assert.Same(a, b);
        Assert.Single(queue.PendingFor(agent, Now));
    }

    [Fact]
    public void Pending_is_ordered_by_priority_then_creation()
    {
        var queue = new AgentCommandQueue();
        var agent = Guid.NewGuid();
        var low = queue.Enqueue(AgentCommand.Create(agent, AgentCommandType.CollectInventory, "{}", "a", Guid.NewGuid(), Now, TimeSpan.FromMinutes(5), priority: 1));
        var high = queue.Enqueue(AgentCommand.Create(agent, AgentCommandType.RestartContainer, "{}", "b", Guid.NewGuid(), Now.AddSeconds(1), TimeSpan.FromMinutes(5), priority: 10));

        Assert.Equal(new[] { high, low }, queue.PendingFor(agent, Now.AddSeconds(2)));
    }
}
