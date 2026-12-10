using System.Text.Json;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Sql;

/// <summary>Lista as pastas permitidas e testa a gravação numa pasta de entrega (SDD §21.5).</summary>
public sealed class ShippingFolderCommandHandler : IAgentCommandHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ShippingFolders _folders;
    private readonly bool _browse;

    private ShippingFolderCommandHandler(ShippingFolders folders, bool browse) { _folders = folders; _browse = browse; }

    public static (IAgentCommandHandler Browse, IAgentCommandHandler Test) All(ShippingFolders folders)
        => (new ShippingFolderCommandHandler(folders, true), new ShippingFolderCommandHandler(folders, false));

    public string CommandType => _browse ? "BrowseFolders" : "TestShippingPath";

    public async Task<AgentCommandResult> ExecuteAsync(AgentCommandEnvelope command, CancellationToken ct)
    {
        if (_browse)
        {
            var tree = _folders.Browse();
            return AgentCommandResult.Success(command.Id, JsonSerializer.Serialize(tree, Json));
        }

        string? path;
        try
        {
            using var doc = JsonDocument.Parse(command.Payload);
            path = doc.RootElement.TryGetProperty("path", out var p) ? p.GetString() : null;
        }
        catch (JsonException) { return AgentCommandResult.Failure(command.Id, "Payload inválido."); }
        if (string.IsNullOrWhiteSpace(path) || path.Length > 400) return AgentCommandResult.Failure(command.Id, "Pasta não informada.");

        var r = await _folders.TestWriteAsync(path, ct);
        return r.Succeeded
            ? AgentCommandResult.Success(command.Id, JsonSerializer.Serialize(new { path = path.Trim(), writable = true }, Json))
            : AgentCommandResult.Failure(command.Id, r.Error ?? "Falha no teste de gravação.");
    }
}
