using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;

namespace Bonomi.BIM.Api.Tests;

/// <summary>SDD §14.8: reiniciar a API (recriar o container) não pode derrubar as sessões dos usuários.</summary>
public sealed class DataProtectionTests : IDisposable
{
    private readonly string _keys = Directory.CreateTempSubdirectory("bim-keys-").FullName;
    private readonly string _db = $"bim-dp-{Guid.NewGuid()}";

    private sealed class Factory(string keys, string db) : BimApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Database:InMemoryName", db);
            builder.UseSetting("DataProtection:KeysDirectory", keys);
        }
    }

    [Fact]
    public async Task Token_emitido_antes_do_restart_continua_valido_depois()
    {
        string token;
        await using (var first = new Factory(_keys, _db))
        {
            var resp = await first.LoginAsync(BimApiFactory.AdminEmail, BimApiFactory.AdminPassword);
            resp.EnsureSuccessStatusCode();
            token = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
        }

        Assert.NotEmpty(Directory.GetFiles(_keys, "*.xml"));

        await using var second = new Factory(_keys, _db);
        var client = second.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var me = await client.GetAsync("/api/v1/users/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    public void Dispose() => Directory.Delete(_keys, recursive: true);
}
