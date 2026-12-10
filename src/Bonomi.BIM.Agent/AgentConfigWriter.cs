using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bonomi.BIM.Agent;

/// <summary>
/// "Bonomi.BIM.Agent configure Agent:Chave=valor ...": grava o agent.json usado pelo serviço (SDD §29, D50–D51).
/// Mescla com o que já existe (reinstalar não perde a configuração), valor vazio remove a chave e, no Linux, deixa o
/// arquivo só para o dono (0600). No Windows o instalador restringe a ACL a Administradores e SYSTEM.
/// </summary>
public static class AgentConfigWriter
{
    public static void Apply(string path, IEnumerable<string> settings)
    {
        var root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject() : new JsonObject();
        foreach (var setting in settings)
        {
            var eq = setting.IndexOf('=');
            if (eq <= 0) throw new ArgumentException($"Use Chave=valor: {setting}");
            var keys = setting[..eq].Split(':');
            if (keys[0] != "Agent" || keys.Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException($"Só chaves Agent:...: {setting[..eq]}");
            var value = setting[(eq + 1)..];
            var node = root;
            foreach (var k in keys[..^1])
            {
                if (node[k] is not JsonObject child) node[k] = child = new JsonObject();
                node = child;
            }
            if (value.Length == 0) node.Remove(keys[^1]);
            else node[keys[^1]] = value;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, overwrite: true);
    }
}
