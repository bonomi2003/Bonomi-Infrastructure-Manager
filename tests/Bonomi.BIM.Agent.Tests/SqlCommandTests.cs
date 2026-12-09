using System.Text.Json;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Agent.Sql;
using Bonomi.BIM.Agent.SqlServer;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Tests;

[Trait("Req", "RF068")]
public class SqlCommandTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class SlowExecutor : IBackupExecutor
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(string, SqlBackupKind)> Runs { get; } = new();
        public async Task<BackupReport> BackupAsync(string database, SqlBackupKind kind, CancellationToken ct, Guid? commandId = null)
        {
            Runs.Add((database, kind));
            await Release.Task;
            return new BackupReport("MSSQLSERVER", database, kind == SqlBackupKind.Full ? "Full" : "TransactionLog", true, null, "f.bak", "/b/f.bak", 1,
                new string('a', 64), 1, 2, 1, 0, null, null, Guid.NewGuid(), Now, Now, commandId);
        }
        public Task<LastBackups> GetLastBackupsAsync(string database, CancellationToken ct) => Task.FromResult(new LastBackups(null, null));
        public string LocalPathOf(BackupReport report) => "/x";
    }

    private sealed class Gateway : IAgentGateway, ISqlGateway
    {
        public Queue<AgentCommandEnvelope> Pending { get; } = new();
        public List<AgentCommandResult> Results { get; } = new();
        public List<BackupReport> Backups { get; } = new();
        public Task<int> ReportInventoryAsync(IReadOnlyList<ContainerReport> c, CancellationToken ct) => Task.FromResult(0);
        public Task<IReadOnlyList<AgentCommandEnvelope>> PullCommandsAsync(int max, CancellationToken ct)
        {
            var l = Pending.ToList();
            Pending.Clear();
            return Task.FromResult<IReadOnlyList<AgentCommandEnvelope>>(l);
        }
        public Task ReportCommandResultAsync(AgentCommandResult r, CancellationToken ct) { lock (Results) Results.Add(r); return Task.CompletedTask; }
        public Task ReportDatabasesAsync(IReadOnlyList<DatabaseReport> d, CancellationToken ct) => Task.CompletedTask;
        public Task ReportBackupAsync(BackupReport b, CancellationToken ct) { lock (Backups) Backups.Add(b); return Task.CompletedTask; }
    }

    private static AgentCommandEnvelope Cmd(string type, string payload) => new(Guid.NewGuid(), type, payload, Guid.NewGuid().ToString(), Now.AddMinutes(15));

    [Fact]
    public async Task Long_backup_does_not_block_the_cycle_and_reports_when_done()
    {
        var executor = new SlowExecutor();
        var gateway = new Gateway();
        var coordinator = new SqlBackupCoordinator(executor, null, () => Now);
        var dispatcher = new CommandDispatcher(SqlBackupCommandHandler.All(coordinator, () => gateway), () => Now);
        var cycle = new AgentCycle(null, dispatcher, () => Now, TimeSpan.FromSeconds(15), waitForCommands: TimeSpan.FromMilliseconds(50));
        var cmd = Cmd("BackupFull", JsonSerializer.Serialize(new { database = "FiadoDigital" }));
        gateway.Pending.Enqueue(cmd);

        await cycle.RunOnceAsync(gateway, 1, default);
        Assert.Empty(gateway.Results);
        Assert.Equal(("FiadoDigital", SqlBackupKind.Full), Assert.Single(executor.Runs));

        executor.Release.SetResult();
        await WaitUntil(() => gateway.Results.Count == 1);
        Assert.True(gateway.Results[0].Succeeded);
        Assert.Equal(cmd.Id, Assert.Single(gateway.Backups).CommandId);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("nada")]
    public async Task Missing_database_fails(string payload)
    {
        var gateway = new Gateway();
        var coordinator = new SqlBackupCoordinator(new SlowExecutor(), null, () => Now);
        var handler = SqlBackupCommandHandler.All(coordinator, () => gateway).Single(h => h.CommandType == "BackupLog");
        var r = await handler.ExecuteAsync(Cmd("BackupLog", payload), default);
        Assert.False(r.Succeeded);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }
}
