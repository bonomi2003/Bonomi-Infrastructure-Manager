using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Api.Endpoints;

/// <summary>
/// Pacotes e instaladores do agente servidos pelo BIM (SDD §29, D48–D49). Rotas anônimas e só de leitura: nada aqui é
/// segredo; quem autoriza o agente é o token de uso único do cadastro. Só arquivos com nome de pacote, sem caminhos.
/// </summary>
internal static partial class AgentPackageEndpoints
{
    [GeneratedRegex(@"^bonomi-agent-(?<rid>(win|linux)-(x64|arm64))\.(zip|tar\.gz)$")]
    private static partial Regex PackageName();

    private static readonly ConcurrentDictionary<string, (DateTime Modified, long Size, string Sha)> Hashes = new();

    public static void MapAgentPackageEndpoints(this WebApplication app)
    {
        var dir = app.Configuration["AgentPackages:Directory"] ?? Path.Combine(AppContext.BaseDirectory, "agent-packages");
        var g = app.MapGroup("/agent").WithTags("AgentPackages").AllowAnonymous();
        // A URL do pacote não muda entre versões: sem isto a Cloudflare entrega o pacote antigo depois de uma atualização (SDD §42, D94).
        g.AddEndpointFilter((ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(ctx);
        });

        g.MapGet("/packages", () =>
        {
            var packages = Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir).Select(Path.GetFileName).OfType<string>()
                    .Select(f => (File: f, Match: PackageName().Match(f))).Where(x => x.Match.Success)
                    .Select(x => Describe(Path.Combine(dir, x.File), x.File, x.Match.Groups["rid"].Value)).OrderBy(p => p.File).ToList()
                : [];
            var versionFile = Path.Combine(dir, "VERSION");
            var version = File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : null;
            return Results.Ok(new AgentPackageListDto(version, packages));
        });

        g.MapGet("/packages/{file}", (string file) =>
        {
            if (!PackageName().IsMatch(file)) return Results.NotFound();
            var path = Path.Combine(dir, file);
            return File.Exists(path) ? Results.File(path, "application/octet-stream", file) : Results.NotFound();
        });

        foreach (var script in new[] { "install.ps1", "install.sh" })
            g.MapGet("/" + script, () =>
            {
                var path = Path.Combine(dir, script);
                return File.Exists(path) ? Results.File(path, "text/plain; charset=utf-8") : Results.NotFound();
            });
    }

    private static AgentPackageDto Describe(string path, string file, string rid)
    {
        var info = new FileInfo(path);
        var cached = Hashes.AddOrUpdate(path,
            _ => Hash(info),
            (_, old) => old.Modified == info.LastWriteTimeUtc && old.Size == info.Length ? old : Hash(info));
        return new AgentPackageDto(file, rid, cached.Size, cached.Sha);
    }

    private static (DateTime, long, string) Hash(FileInfo info)
    {
        using var s = info.OpenRead();
        return (info.LastWriteTimeUtc, info.Length, Convert.ToHexStringLower(SHA256.HashData(s)));
    }
}
