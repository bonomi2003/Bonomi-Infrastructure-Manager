using Bonomi.BIM.Agent.SqlServer.Sync;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>Escolha e teste da pasta de entrega pela tela (SDD §21.5).</summary>
public sealed class ShippingFoldersTests : IDisposable
{
    private readonly string _root = Files.TempDir();
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public void Lists_subfolders_of_the_allowed_roots_only()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sql02", "FiadoDigital"));
        Directory.CreateDirectory(Path.Combine(_root, "sql01"));
        File.WriteAllText(Path.Combine(_root, "arquivo.txt"), "x");

        var tree = new ShippingFolders([_root]).Browse();

        var root = Assert.Single(tree.Roots);
        Assert.Equal(_root, root.Path);
        Assert.Equal(["sql01", "sql02"], root.Children.Select(c => c.Name));
        Assert.Equal(Path.Combine(_root, "sql02", "FiadoDigital"), Assert.Single(root.Children[1].Children).Path);
        Assert.Null(tree.Error);
    }

    [Fact]
    public void Without_roots_explains_how_to_configure()
    {
        var tree = new ShippingFolders([]).Browse();
        Assert.Empty(tree.Roots);
        Assert.Contains("ShippingRoots", tree.Error);
    }

    [Fact]
    public void Missing_root_is_reported_not_thrown()
    {
        var tree = new ShippingFolders([Path.Combine(_root, "nao-existe")]).Browse();
        Assert.Contains("não existe", Assert.Single(tree.Roots).Error);
    }

    [Fact]
    public void Limits_depth_and_entries()
    {
        var deep = Path.Combine(_root, "a", "b", "c", "d", "e");
        Directory.CreateDirectory(deep);
        for (var i = 0; i < 20; i++) Directory.CreateDirectory(Path.Combine(_root, $"x{i:00}"));

        var tree = new ShippingFolders([_root], maxDepth: 3, maxEntries: 10).Browse();
        var root = Assert.Single(tree.Roots);
        Assert.True(tree.Truncated);
        Assert.True(Count(root) <= 10);
        var a = root.Children.FirstOrDefault(c => c.Name == "a");
        if (a is not null) Assert.Empty(a.Children[0].Children[0].Children); // a/b/c sem filhos (profundidade 3)
    }

    private static int Count(FolderNode n) => n.Children.Count + n.Children.Sum(Count);

    [Fact]
    public async Task Write_test_creates_and_removes_a_probe_file()
    {
        var target = Path.Combine(_root, "sql02");
        var r = await new ShippingFolders([_root]).TestWriteAsync(target, default);
        Assert.True(r.Succeeded, r.Error);
        Assert.True(Directory.Exists(target));
        Assert.Empty(Directory.GetFiles(target));
    }

    [Theory]
    [InlineData(@"\\SQL-02\bim-inbox")]
    [InlineData("relativa/pasta")]
    public async Task Write_test_rejects_paths_that_are_not_absolute_on_this_server(string path)
    {
        if (OperatingSystem.IsWindows() && path.StartsWith(@"\\")) return; // UNC é absoluto no Windows
        var r = await new ShippingFolders([_root]).TestWriteAsync(path, default);
        Assert.False(r.Succeeded);
        Assert.Contains("absoluto", r.Error);
    }

    [Fact]
    public async Task Write_test_reports_unwritable_folder()
    {
        var file = Path.Combine(_root, "arquivo");
        File.WriteAllText(file, "x");
        var r = await new ShippingFolders([_root]).TestWriteAsync(Path.Combine(file, "sub"), default);
        Assert.False(r.Succeeded);
        Assert.NotNull(r.Error);
    }
}
