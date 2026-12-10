using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Bonomi.BIM.Api.Tests;

public class BimApiFactory : WebApplicationFactory<Program>
{
    public const string AdminEmail = "admin@bim.test";
    public const string AdminPassword = "Adm1n!Senha-Forte";

    protected virtual bool RequireMfa => false;
    protected virtual int AuthRateLimit => 100_000;

    /// <summary>Pasta de pacotes do agente servida em /agent/ (SDD §29, D48–D49).</summary>
    public string AgentPackagesDirectory { get; } = Directory.CreateTempSubdirectory("bim-agent-packages").FullName;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Database:Provider", "InMemory");
        builder.UseSetting("Database:InMemoryName", $"bim-tests-{Guid.NewGuid()}");
        builder.UseSetting("Database:ApplyMigrations", "true");
        builder.UseSetting("Monitoring:WorkersEnabled", "false");
        builder.UseSetting("Audit:CheckpointDirectory", Path.Combine(Path.GetTempPath(), $"bim-audit-{Guid.NewGuid():N}"));
        builder.UseSetting("Security:AuthRateLimitPerMinute", AuthRateLimit.ToString());
        builder.UseSetting("Bootstrap:AdminEmail", AdminEmail);
        builder.UseSetting("Bootstrap:AdminPassword", AdminPassword);
        builder.UseSetting("Security:RequireMfaForAdmins", RequireMfa ? "true" : "false");
        builder.UseSetting("AgentPackages:Directory", AgentPackagesDirectory);
        builder.UseSetting("AgentGateway:PublicUrl", "https://10.8.0.10:8443");
    }

    public async Task<HttpResponseMessage> LoginAsync(string email, string password, string? twoFactorCode = null)
        => await CreateClient().PostAsJsonAsync("/api/v1/auth/login",
            new Dictionary<string, string?> { ["email"] = email, ["password"] = password, ["twoFactorCode"] = twoFactorCode });

    public async Task<HttpClient> CreateClientForAsync(string email, string password, string? twoFactorCode = null)
    {
        var resp = await LoginAsync(email, password, twoFactorCode);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", json.GetProperty("accessToken").GetString());
        return client;
    }

    public Task<HttpClient> CreateAdminClientAsync() => CreateClientForAsync(AdminEmail, AdminPassword);
}

public sealed class BimApiFactoryWithMfa : BimApiFactory
{
    protected override bool RequireMfa => true;
}
