using System.Net;
using System.Net.Http.Json;
using Bonomi.BIM.Contracts.Acronis;
using Bonomi.BIM.Contracts.Users;

namespace Bonomi.BIM.Api.Tests;

[Trait("Module", "MOD-07")]
public sealed class AcronisApiTests(BimApiFactory f, FakeAcronisServer acronis) : IClassFixture<BimApiFactory>, IClassFixture<FakeAcronisServer>
{
    [Fact, Trait("Req", "RF071")]
    public async Task Configure_test_sync_and_list_respecting_permissions()
    {
        var admin = await f.CreateAdminClientAsync();
        var resp = await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest("devops-acronis@bim.test", "Us3r!Senha-Forte", ["DevOps"]));
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
        var devops = await f.CreateClientForAsync("devops-acronis@bim.test", "Us3r!Senha-Forte");

        Assert.False((await devops.GetFromJsonAsync<AcronisIntegrationDto>("/api/v1/integrations/acronis"))!.Configured);
        var request = new SaveAcronisIntegrationRequest(true, acronis.Url, "client-1", null, "segredo-acronis");
        Assert.Equal(HttpStatusCode.Forbidden, (await devops.PutAsJsonAsync("/api/v1/integrations/acronis", request)).StatusCode);

        var bad = await admin.PutAsJsonAsync("/api/v1/integrations/acronis", request with { DatacenterUrl = "http://acronis.exemplo.com" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var saved = await admin.PutAsJsonAsync("/api/v1/integrations/acronis", request);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.DoesNotContain("segredo-acronis", await saved.Content.ReadAsStringAsync());

        var test = (await (await admin.PostAsync("/api/v1/integrations/acronis/test", null)).Content.ReadFromJsonAsync<AcronisSyncResult>())!;
        Assert.True(test.Ok, test.Error);
        Assert.Equal(2, test.Machines);

        var sync = (await (await admin.PostAsync("/api/v1/integrations/acronis/sync", null)).Content.ReadFromJsonAsync<AcronisSyncResult>())!;
        Assert.True(sync.Ok, sync.Error);
        Assert.Equal(2, sync.Added);

        var list = (await devops.GetFromJsonAsync<List<AcronisWorkloadDto>>("/api/v1/integrations/acronis/workloads"))!;
        Assert.Equal(["NOTEBOOK", "SQL-01"], list.Select(w => w.Name));
        Assert.Equal(2, list[0].StatusLevel);
        var dto = (await devops.GetFromJsonAsync<AcronisIntegrationDto>("/api/v1/integrations/acronis"))!;
        Assert.True(dto.SecretConfigured);
        Assert.NotNull(dto.LastSyncAt);
        Assert.Equal(2, dto.Machines);

        // Só a chave muda: segredo errado aparece como erro, sem vazar.
        await admin.PutAsJsonAsync("/api/v1/integrations/acronis", request with { ClientSecret = "SEGREDO-ERRADO" });
        var failed = (await (await admin.PostAsync("/api/v1/integrations/acronis/sync", null)).Content.ReadFromJsonAsync<AcronisSyncResult>())!;
        Assert.False(failed.Ok);
        Assert.Contains("401", failed.Error);
        Assert.DoesNotContain("SEGREDO-ERRADO", await admin.GetStringAsync("/api/v1/integrations/acronis"));
    }
}
