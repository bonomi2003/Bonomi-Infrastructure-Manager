namespace Bonomi.BIM.Agent.SqlServer.Sync;

public sealed record FolderNode(string Name, string Path, IReadOnlyList<FolderNode> Children, string? Error = null);

public sealed record FolderTree(IReadOnlyList<FolderNode> Roots, bool Truncated, string? Error = null);

public sealed record WriteTestResult(bool Succeeded, string? Error);

/// <summary>
/// Pastas de entrega vistas por este agente (SDD §21.5). Só lista dentro das raízes configuradas em
/// Agent:SqlServer:ShippingRoots, nunca o disco inteiro, com limite de profundidade e de quantidade.
/// </summary>
public sealed class ShippingFolders(IReadOnlyList<string> roots, int maxDepth = 3, int maxEntries = 500)
{
    public FolderTree Browse()
    {
        var valid = roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).Distinct().ToList();
        if (valid.Count == 0)
            return new FolderTree([], false, "Nenhuma raiz configurada neste agente (Agent__SqlServer__ShippingRoots__0).");
        var budget = maxEntries;
        var truncated = false;
        var result = new List<FolderNode>();
        foreach (var root in valid)
        {
            if (!Path.IsPathFullyQualified(root)) { result.Add(new FolderNode(root, root, [], "Raiz não é um caminho absoluto.")); continue; }
            if (!Directory.Exists(root)) { result.Add(new FolderNode(root, root, [], "Pasta não existe ou não está acessível.")); continue; }
            result.Add(new FolderNode(root, root, Children(root, 1, ref budget, ref truncated)));
        }
        return new FolderTree(result, truncated);
    }

    private List<FolderNode> Children(string dir, int depth, ref int budget, ref bool truncated)
    {
        var list = new List<FolderNode>();
        if (depth > maxDepth) return list;
        string[] subdirs;
        try { subdirs = Directory.GetDirectories(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return list; }
        Array.Sort(subdirs, StringComparer.OrdinalIgnoreCase);
        foreach (var sub in subdirs)
        {
            if (budget <= 0) { truncated = true; break; }
            budget--;
            var name = System.IO.Path.GetFileName(sub);
            var node = new FolderNode(name, sub, []);
            list.Add(node);
            var kids = Children(sub, depth + 1, ref budget, ref truncated);
            list[^1] = node with { Children = kids };
        }
        return list;
    }

    /// <summary>Grava, lê e apaga um arquivo de teste na pasta (criando-a se preciso), como o envio faria.</summary>
    public async Task<WriteTestResult> TestWriteAsync(string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path.Trim()))
            return new WriteTestResult(false, $"'{path}' não é um caminho absoluto neste servidor.");
        var dir = path.Trim();
        var probe = System.IO.Path.Combine(dir, $".bim-teste-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(probe, "BIM", ct);
            var back = await File.ReadAllTextAsync(probe, ct);
            File.Delete(probe);
            return back == "BIM" ? new WriteTestResult(true, null) : new WriteTestResult(false, "O arquivo de teste voltou diferente.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            try { if (File.Exists(probe)) File.Delete(probe); } catch { /* melhor esforço */ }
            return new WriteTestResult(false, $"Não foi possível gravar em '{dir}': {ex.Message}");
        }
    }
}
