using System.Text.Json;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Databases;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Agents;

namespace Bonomi.BIM.UnitTests.Application;

/// <summary>Restauração a ponto no tempo: pré-visualização, comando e histórico (RF074, SDD §20.4).</summary>
[Trait("Req", "RF074")]
public class PointInTimeServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Actor Dba = new("dba@bonomi", "10.0.0.7");
    private static readonly Guid Fork = Guid.NewGuid();
    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _servers = new();
    private readonly InMemoryDatabaseRepository _dbs = new();
    private readonly InMemoryAgentCommandRepository _commands = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly DatabaseService _sut;

    public PointInTimeServiceTests() => _sut = new DatabaseService(_servers, _dbs, _commands, _audit, _clock);

    private static BackupReport Report(string type, decimal first, decimal last, DateTimeOffset finished)
        => new("MSSQLSERVER", "FiadoDigital", type, true, null, $"{type}_{last}.bak", $"/b/{type}_{last}.bak", 1000, new string('a', 64),
            first, last, first, 0, Fork, Fork, Guid.NewGuid(), finished.AddSeconds(-2), finished, null);

    private async Task<Guid> DatabaseWithChainAsync()
    {
        var serverService = new ServerService(_servers, _audit, _clock, new FakeCertificateAuthority(), _commands);
        var reg = await serverService.RegisterAsync(new CreateServerRequest("SQL-01", null, "10.8.0.21", null, Guid.NewGuid(), null, null, null), Dba, default);
        var en = await serverService.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.4.0", "CSR"), "ip", default);
        var thumb = _servers.Servers.Single(s => s.Id == reg.Server.Id).Agent!.CertificateThumbprint!;
        await _sut.ReportDatabasesAsync(en.AgentId, thumb,
            [new("MSSQLSERVER", "16.0", "Express", 4, "FiadoDigital", "ONLINE", "FULL", 1, 1, 1, 0),
             new("MSSQLSERVER", "16.0", "Express", 4, "Copia", "ONLINE", "FULL", 1, 1, 1, 0)], default);
        await _sut.ReportBackupAsync(en.AgentId, thumb, Report("Full", 10, 20, Now.AddHours(-10)), default);
        await _sut.ReportBackupAsync(en.AgentId, thumb, Report("TransactionLog", 15, 30, Now.AddHours(-9)), default);
        await _sut.ReportBackupAsync(en.AgentId, thumb, Report("TransactionLog", 30, 40, Now.AddHours(-8)), default);
        return _dbs.Databases.Single(d => d.Name == "FiadoDigital").Id;
    }

    [Fact]
    public async Task Window_and_preview_show_the_plan()
    {
        var id = await DatabaseWithChainAsync();

        var window = await _sut.GetRecoveryWindowAsync(id, default);
        Assert.Equal((Now.AddHours(-10), Now.AddHours(-8)), (window.Earliest, window.Latest));

        var preview = await _sut.PreviewPointInTimeAsync(id, new PointInTimeRestoreRequest(Now.AddHours(-8.5), null), default);
        Assert.Equal(["Full_20.bak", "TransactionLog_30.bak", "TransactionLog_40.bak"], preview.Files.Select(f => f.FileName));
        Assert.Equal("FiadoDigital_pit_20261210_0330", preview.TargetDatabase);
        Assert.Equal(3000, preview.TotalBytes);
    }

    [Fact]
    public async Task Restore_creates_the_command_with_the_plan_and_audits()
    {
        var id = await DatabaseWithChainAsync();

        var accepted = await _sut.RequestPointInTimeAsync(id, new PointInTimeRestoreRequest(Now.AddHours(-8.5), "FiadoDigital_antes_do_erro"), "k1", Dba, default);
        var again = await _sut.RequestPointInTimeAsync(id, new PointInTimeRestoreRequest(Now.AddHours(-8.5), "FiadoDigital_antes_do_erro"), "k1", Dba, default);

        Assert.Equal(accepted.OperationId, again.OperationId);
        var cmd = Assert.Single(_commands.Commands);
        Assert.Equal(AgentCommandType.PointInTimeRestore, cmd.CommandType);
        using var payload = JsonDocument.Parse(cmd.Payload);
        Assert.Equal("FiadoDigital", payload.RootElement.GetProperty("database").GetString());
        Assert.Equal("FiadoDigital_antes_do_erro", payload.RootElement.GetProperty("targetDatabase").GetString());
        Assert.Equal(3, payload.RootElement.GetProperty("files").GetArrayLength());
        Assert.Equal("Full", payload.RootElement.GetProperty("files")[0].GetProperty("type").GetString());
        Assert.Equal(Now.AddHours(-8.5), payload.RootElement.GetProperty("stopAtUtc").GetDateTimeOffset());
        Assert.Contains(_audit.Entries, a => a.Action == "database.point-in-time" && a.Details!.Contains("FiadoDigital_antes_do_erro"));

        var history = Assert.Single(await _sut.ListPointInTimeRestoresAsync(id, default));
        Assert.Equal(("FiadoDigital_antes_do_erro", Now.AddHours(-8.5), "Pending"), (history.TargetDatabase, history.PointInTime, history.Status));
    }

    [Theory]
    [InlineData("Copia", "já existe")]
    [InlineData("FiadoDigital", "já existe")]
    [InlineData("nome com espaço", "inválido")]
    public async Task Bad_target_names_are_refused(string target, string message)
    {
        var id = await DatabaseWithChainAsync();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            _sut.RequestPointInTimeAsync(id, new PointInTimeRestoreRequest(Now.AddHours(-8.5), target), null, Dba, default));
        Assert.Contains(message, ex.Message);
        Assert.Empty(_commands.Commands);
    }

    [Fact]
    public async Task Point_outside_the_window_is_refused_with_the_reason()
    {
        var id = await DatabaseWithChainAsync();
        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            _sut.PreviewPointInTimeAsync(id, new PointInTimeRestoreRequest(Now.AddHours(-1), null), default));
        Assert.Contains("mais recente recuperável", ex.Message);
    }
}
