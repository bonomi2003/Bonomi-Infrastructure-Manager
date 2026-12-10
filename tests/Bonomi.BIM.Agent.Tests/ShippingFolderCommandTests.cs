using System.Text.Json;
using Bonomi.BIM.Agent.Sql;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Tests;

/// <summary>Comandos BrowseFolders e TestShippingPath (SDD §21.5).</summary>
public sealed class ShippingFolderCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bim-folders-{Guid.NewGuid():N}");
    public ShippingFolderCommandTests() => Directory.CreateDirectory(Path.Combine(_root, "sql02"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static AgentCommandEnvelope Command(string type, string payload) => new(Guid.NewGuid(), type, payload, Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddMinutes(2));

    [Fact]
    public async Task Browse_returns_the_tree_as_json()
    {
        var (browse, _) = ShippingFolderCommandHandler.All(new ShippingFolders([_root]));
        var r = await browse.ExecuteAsync(Command("BrowseFolders", "{}"), default);

        Assert.Equal("BrowseFolders", browse.CommandType);
        Assert.True(r.Succeeded, r.Error);
        using var doc = JsonDocument.Parse(r.Result!);
        var root = doc.RootElement.GetProperty("roots")[0];
        Assert.Equal(_root, root.GetProperty("path").GetString());
        Assert.Equal("sql02", root.GetProperty("children")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Write_test_succeeds_and_fails_with_the_reason()
    {
        var (_, test) = ShippingFolderCommandHandler.All(new ShippingFolders([_root]));
        Assert.Equal("TestShippingPath", test.CommandType);

        var ok = await test.ExecuteAsync(Command("TestShippingPath", JsonSerializer.Serialize(new { path = Path.Combine(_root, "sql02") })), default);
        Assert.True(ok.Succeeded, ok.Error);

        var bad = await test.ExecuteAsync(Command("TestShippingPath", """{"path":"relativa"}"""), default);
        Assert.False(bad.Succeeded);
        Assert.Contains("absoluto", bad.Error);

        var empty = await test.ExecuteAsync(Command("TestShippingPath", "{}"), default);
        Assert.False(empty.Succeeded);
    }
}
