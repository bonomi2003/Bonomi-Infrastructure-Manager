using System.Text.Json;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Agent.SqlServer;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Sql;

/// <summary>BackupFull / BackupLog pedidos pela tela (RF068, SDD §14.3). Payload: {"database": "..."}.</summary>
public sealed class SqlBackupCommandHandler(string commandType, SqlBackupKind kind, SqlBackupCoordinator coordinator, Func<ISqlGateway?> gateway)
    : IAgentCommandHandler
{
    public string CommandType => commandType;

    public static IEnumerable<IAgentCommandHandler> All(SqlBackupCoordinator coordinator, Func<ISqlGateway?> gateway) =>
    [
        new SqlBackupCommandHandler("BackupFull", SqlBackupKind.Full, coordinator, gateway),
        new SqlBackupCommandHandler("BackupLog", SqlBackupKind.Log, coordinator, gateway),
    ];

    public async Task<AgentCommandResult> ExecuteAsync(AgentCommandEnvelope command, CancellationToken ct)
    {
        string? database;
        try
        {
            using var doc = JsonDocument.Parse(command.Payload);
            database = doc.RootElement.TryGetProperty("database", out var d) ? d.GetString() : null;
        }
        catch (JsonException) { return AgentCommandResult.Failure(command.Id, "Payload inválido."); }
        if (string.IsNullOrWhiteSpace(database) || database.Length > 128) return AgentCommandResult.Failure(command.Id, "Banco não informado.");
        if (gateway() is not { } gw) return AgentCommandResult.Failure(command.Id, "Canal com o BIM indisponível.");

        var report = await coordinator.RunAsync(gw, database, kind, command.Id, ct);
        return report.Succeeded
            ? AgentCommandResult.Success(command.Id, report.TransferError is null ? report.FileName! : $"{report.FileName} (transferência: {report.TransferError})")
            : AgentCommandResult.Failure(command.Id, report.Error ?? "Falha no backup.");
    }
}
