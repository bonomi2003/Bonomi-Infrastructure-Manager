using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Docker;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Databases;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;

namespace Bonomi.BIM.UnitTests.Application;

/// <summary>Sprint 15 (SDD §25): opções, diagnóstico e banco novo pela aplicação.</summary>
[Trait("Module", "MOD-06")]
public class SqlDiagnosticsServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Actor Dba = new("dba@bonomi", "10.0.0.7");
    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _servers = new();
    private readonly InMemoryDatabaseRepository _dbs = new();
    private readonly InMemoryAgentCommandRepository _commands = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly ServerService _serverService;
    private readonly DatabaseService _sut;
    private readonly DockerService _docker;

    public SqlDiagnosticsServiceTests()
    {
        _serverService = new ServerService(_servers, _audit, _clock, new FakeCertificateAuthority(), _commands, null);
        _sut = new DatabaseService(_servers, _dbs, _commands, _audit, _clock);
        _docker = new DockerService(_servers, new InMemoryDockerRepository(), _commands, _audit, _clock);
    }

    private async Task<(Guid ServerId, Guid AgentId, string Thumb)> SetupAsync()
    {
        var reg = await _serverService.RegisterAsync(new CreateServerRequest("SQL-01", null, "10.8.0.21", null, Guid.NewGuid(), null, null, null), Dba, default);
        var en = await _serverService.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.3.0", "CSR"), "ip", default);
        var thumb = _servers.Servers.Single(s => s.Id == reg.Server.Id).Agent!.CertificateThumbprint!;
        await _sut.ReportDatabasesAsync(en.AgentId, thumb, [
            new DatabaseReport("SQLEXPRESS", "16.0", "Express", 4, "LabDb", "ONLINE", "FULL", 1, 1, 1, 2, AutoClose: true, AutoShrink: false,
                PageVerify: "CHECKSUM", BlockedSessions: 2, LongestBlockSeconds: 40),
            new DatabaseReport("SQLEXPRESS", "16.0", "Express", 4, "Outro", "ONLINE", "FULL", 1, 1, 1, 0, false, false, "CHECKSUM", 0, 0)], default);
        return (reg.Server.Id, en.AgentId, thumb);
    }

    [Fact, Trait("Req", "RF055")]
    public async Task Dto_carries_options_warnings_and_blocking()
    {
        var (serverId, _, _) = await SetupAsync();
        var lab = (await _sut.ListDatabasesAsync(serverId, default)).Single(d => d.Name == "LabDb");

        Assert.True(lab.AutoClose);
        Assert.Equal(["AUTO_CLOSE ligado"], lab.OptionWarnings);
        Assert.Equal(2, lab.BlockedSessions);
        Assert.Equal(40, lab.LongestBlockSeconds);
    }

    [Fact, Trait("Req", "RF055")]
    public async Task Fix_options_is_queued_for_a_database_with_warnings_and_audited()
    {
        await SetupAsync();
        var lab = _dbs.Databases.Single(d => d.Name == "LabDb");

        var op = await _sut.RequestFixOptionsAsync(lab.Id, Dba, default);

        var cmd = Assert.Single(_commands.Commands);
        Assert.Equal(AgentCommandType.SetDatabaseOption, cmd.CommandType);
        Assert.Contains("\"database\":\"LabDb\"", cmd.Payload);
        Assert.Contains("\"autoClose\":false", cmd.Payload);
        Assert.Equal("SetDatabaseOption", op.OperationType);
        Assert.Contains(_audit.Entries, e => e.Action == "database.options.fix" && e.Details!.Contains("AUTO_CLOSE ligado"));
        await Assert.ThrowsAsync<ConflictException>(() => _sut.RequestFixOptionsAsync(_dbs.Databases.Single(d => d.Name == "Outro").Id, Dba, default));
    }

    [Theory, Trait("Req", "RF052")]
    [InlineData("queries", "cpu")]
    [InlineData("queries", "reads")]
    [InlineData("blocking", null)]
    [InlineData("deadlocks", null)]
    public async Task Diagnostics_are_requested_from_the_server_agent(string kind, string? orderBy)
    {
        var (serverId, _, _) = await SetupAsync();

        var op = await _sut.RequestDiagnosticsAsync(serverId, new SqlDiagnosticsRequest(kind, orderBy), Dba, default);

        var cmd = Assert.Single(_commands.Commands);
        Assert.Equal(AgentCommandType.SqlDiagnostics, cmd.CommandType);
        Assert.Contains($"\"kind\":\"{kind}\"", cmd.Payload);
        Assert.Equal("SqlDiagnostics", op.OperationType);
        Assert.Contains(_audit.Entries, e => e.Action == "database.diagnostics" && e.Details!.Contains(kind));
    }

    [Theory]
    [InlineData("tudo", null)]
    [InlineData("queries", "memoria")]
    public async Task Diagnostics_reject_unknown_kinds(string kind, string? orderBy)
    {
        var (serverId, _, _) = await SetupAsync();
        await Assert.ThrowsAsync<DomainException>(() => _sut.RequestDiagnosticsAsync(serverId, new SqlDiagnosticsRequest(kind, orderBy), Dba, default));
    }

    [Fact, Trait("Req", "RF052")]
    public async Task Diagnostics_result_is_kept_large_and_not_audited()
    {
        var (serverId, agentId, thumb) = await SetupAsync();
        var op = await _sut.RequestDiagnosticsAsync(serverId, new SqlDiagnosticsRequest("queries", "cpu"), Dba, default);
        await _docker.PullCommandsAsync(agentId, thumb, 10, default);

        await _docker.ReportCommandResultAsync(agentId, thumb, AgentCommandResult.Success(op.OperationId, new string('q', 40_000)), default);

        Assert.Equal(40_000, (await _docker.GetOperationAsync(op.OperationId, default))!.Result!.Length);
        Assert.DoesNotContain(_audit.Entries, e => (e.Details ?? "").Contains("qqqq"));
    }

    [Fact, Trait("Req", "RF056")]
    public async Task Create_database_validates_the_name_and_queues_the_command()
    {
        var (serverId, _, _) = await SetupAsync();

        var op = await _sut.RequestCreateDatabaseAsync(serverId, new CreateDatabaseRequest("Relatorios", "SIMPLE", null), Dba, default);

        var cmd = Assert.Single(_commands.Commands);
        Assert.Equal(AgentCommandType.CreateDatabase, cmd.CommandType);
        Assert.Contains("\"name\":\"Relatorios\"", cmd.Payload);
        Assert.Contains("\"recoveryModel\":\"SIMPLE\"", cmd.Payload);
        Assert.Contains("\"instance\":\"SQLEXPRESS\"", cmd.Payload);
        Assert.Equal("CreateDatabase", op.OperationType);
        Assert.Contains(_audit.Entries, e => e.Action == "database.create" && e.Target.EndsWith("database/Relatorios"));
        await Assert.ThrowsAsync<DomainException>(() => _sut.RequestCreateDatabaseAsync(serverId, new CreateDatabaseRequest("labdb"), Dba, default));
        await Assert.ThrowsAsync<DomainException>(() => _sut.RequestCreateDatabaseAsync(serverId, new CreateDatabaseRequest("a;b"), Dba, default));
    }
}
