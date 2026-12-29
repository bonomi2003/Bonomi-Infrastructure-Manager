using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Servers;

namespace Bonomi.BIM.Api.Tests;

[Trait("Module", "MOD-03")]
public sealed class AgentPackagesApiTests : IClassFixture<BimApiFactory>
{
    private readonly BimApiFactory _f;
    private static readonly byte[] Zip = Encoding.UTF8.GetBytes("PK-fake-agent-windows");

    public AgentPackagesApiTests(BimApiFactory f)
    {
        _f = f;
        File.WriteAllBytes(Path.Combine(f.AgentPackagesDirectory, "bonomi-agent-win-x64.zip"), Zip);
        File.WriteAllText(Path.Combine(f.AgentPackagesDirectory, "bonomi-agent-linux-x64.tar.gz"), "tar");
        File.WriteAllText(Path.Combine(f.AgentPackagesDirectory, "install.ps1"), "param([string]$Bim)\n# instalador");
        File.WriteAllText(Path.Combine(f.AgentPackagesDirectory, "install.sh"), "#!/bin/sh\n# instalador");
        File.WriteAllText(Path.Combine(f.AgentPackagesDirectory, "VERSION"), "1.19.0");
    }

    [Fact, Trait("Req", "SDD29")]
    public async Task Packages_are_listed_with_sha256_without_login()
    {
        var list = (await _f.CreateClient().GetFromJsonAsync<AgentPackageListDto>("/agent/packages"))!;
        Assert.Equal("1.19.0", list.Version);
        var win = Assert.Single(list.Packages, p => p.Runtime == "win-x64");
        Assert.Equal("bonomi-agent-win-x64.zip", win.File);
        Assert.Equal(Zip.Length, win.Size);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Zip)), win.Sha256);
        Assert.Contains(list.Packages, p => p.Runtime == "linux-x64");
        Assert.DoesNotContain(list.Packages, p => p.File.StartsWith("install"));
    }

    [Fact, Trait("Req", "SDD29")]
    public async Task Package_and_installers_download()
    {
        var http = _f.CreateClient();
        var resp = await http.GetAsync("/agent/packages/bonomi-agent-win-x64.zip");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(Zip, await resp.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/octet-stream", resp.Content.Headers.ContentType?.MediaType);

        var ps1 = await http.GetAsync("/agent/install.ps1");
        Assert.Equal("text/plain", ps1.Content.Headers.ContentType?.MediaType);
        Assert.Contains("param(", await ps1.Content.ReadAsStringAsync());
        Assert.StartsWith("#!/bin/sh", await http.GetStringAsync("/agent/install.sh"));
    }

    [Theory, Trait("Req", "SDD42")]
    [InlineData("/agent/packages")]
    [InlineData("/agent/packages/bonomi-agent-win-x64.zip")]
    [InlineData("/agent/packages/bonomi-agent-win-x64.zip?sha256=abc")]
    [InlineData("/agent/install.ps1")]
    [InlineData("/agent/install.sh")]
    public async Task Nothing_under_agent_is_kept_in_the_cdn_cache(string path)
    {
        var resp = await _f.CreateClient().GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.True(resp.Headers.CacheControl?.NoStore, $"Cache-Control: {resp.Headers.CacheControl}");
    }

    [Theory, Trait("Req", "SDD29")]
    [InlineData("/agent/packages/..%2Fappsettings.json")]
    [InlineData("/agent/packages/VERSION")]
    [InlineData("/agent/packages/install.ps1")]
    [InlineData("/agent/packages/nao-existe.zip")]
    [InlineData("/agent/packages/%2Fetc%2Fpasswd")]
    public async Task Only_agent_packages_are_served(string path)
        => Assert.Equal(HttpStatusCode.NotFound, (await _f.CreateClient().GetAsync(path)).StatusCode);

    [Fact, Trait("Req", "SDD29")]
    public async Task Register_returns_the_agent_gateway_url_for_the_install_command()
    {
        var admin = await _f.CreateAdminClientAsync();
        var resp = await admin.PostAsJsonAsync("/api/v1/servers", new CreateServerRequest("WIN-SQL-01", null, "10.8.0.21", null,
            Bonomi.BIM.Domain.Environments.DefaultEnvironment.EnvironmentId, null, null, null));
        var reg = (await resp.Content.ReadFromJsonAsync<RegisterServerResponse>())!;
        Assert.Equal("https://10.8.0.10:8443", reg.AgentGatewayUrl);
    }
}
