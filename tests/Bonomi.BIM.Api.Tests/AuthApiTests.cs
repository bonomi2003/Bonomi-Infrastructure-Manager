using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bonomi.BIM.Contracts.Users;

namespace Bonomi.BIM.Api.Tests;

[Trait("Req", "RNF005")]
public class AuthApiTests(BimApiFactory factory) : IClassFixture<BimApiFactory>
{
    [Fact]
    public async Task Protected_endpoints_require_authentication()
    {
        var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/servers")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/dashboard/summary")).StatusCode);
    }

    [Fact]
    public async Task Bootstrap_admin_can_log_in_and_read_profile()
    {
        var admin = await factory.CreateAdminClientAsync();
        var me = await admin.GetFromJsonAsync<CurrentUserDto>("/api/v1/users/me");
        Assert.Equal(BimApiFactory.AdminEmail, me!.Email);
        Assert.Contains("SuperAdmin", me.Roles);
        Assert.Contains("servers.write", me.Permissions);
    }

    [Fact]
    public async Task Wrong_password_is_rejected()
        => Assert.Equal(HttpStatusCode.Unauthorized, (await factory.LoginAsync(BimApiFactory.AdminEmail, "errada")).StatusCode);

    [Theory]
    [InlineData("/api/v1/auth/register")]
    [InlineData("/api/v1/auth/forgotPassword")]
    [InlineData("/api/v1/auth/resetPassword")]
    public async Task Self_service_identity_endpoints_are_blocked(string path)
    {
        var resp = await factory.CreateClient().PostAsJsonAsync(path, new { email = "x@y.z", password = "Qualquer!123" });
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Super_admin_creates_viewer_who_can_read_but_not_write()
    {
        var admin = await factory.CreateAdminClientAsync();
        var create = await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest("viewer@bim.test", "V1ewer!Senha-Forte", ["Viewer"]));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var viewer = await factory.CreateClientForAsync("viewer@bim.test", "V1ewer!Senha-Forte");
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/v1/servers")).StatusCode);
        var post = await viewer.PostAsJsonAsync("/api/v1/servers", new { name = "X", privateIp = "10.0.0.1", environmentId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/users")).StatusCode);
    }

    [Fact]
    public async Task Creating_user_with_unknown_role_fails()
    {
        var admin = await factory.CreateAdminClientAsync();
        var resp = await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest("x@bim.test", "X!Senha-Forte-123", ["Hacker"]));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task User_creation_is_audited()
    {
        var admin = await factory.CreateAdminClientAsync();
        await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest("op@bim.test", "0perator!Senha-Forte", ["Operator"]));
        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/v1/audit?take=50");
        Assert.Contains(audit.GetProperty("items").EnumerateArray(), e =>
            e.GetProperty("action").GetString() == "user.create" && e.GetProperty("actor").GetString() == BimApiFactory.AdminEmail);
        Assert.True(audit.GetProperty("chainValid").GetBoolean());
    }
}

[Trait("Req", "RNF004")]
public class MfaApiTests(BimApiFactoryWithMfa factory) : IClassFixture<BimApiFactoryWithMfa>
{
    [Fact]
    public async Task Admin_without_mfa_is_forbidden_until_enrolling_authenticator()
    {
        var admin = await factory.CreateAdminClientAsync();

        var denied = await admin.GetAsync("/api/v1/servers");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("mfa_required", await denied.Content.ReadAsStringAsync());

        // ainda pode configurar o autenticador
        var info = await admin.PostAsJsonAsync("/api/v1/auth/manage/2fa", new { });
        Assert.Equal(HttpStatusCode.OK, info.StatusCode);
        var key = (await info.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sharedKey").GetString()!;

        var enable = await admin.PostAsJsonAsync("/api/v1/auth/manage/2fa",
            new { enable = true, twoFactorCode = Totp.Code(key, DateTimeOffset.UtcNow) });
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

        // login sem código agora pede o segundo fator
        var noCode = await factory.LoginAsync(BimApiFactory.AdminEmail, BimApiFactory.AdminPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, noCode.StatusCode);
        Assert.Contains("RequiresTwoFactor", await noCode.Content.ReadAsStringAsync());

        var withMfa = await factory.CreateClientForAsync(BimApiFactory.AdminEmail, BimApiFactory.AdminPassword, Totp.Code(key, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.OK, (await withMfa.GetAsync("/api/v1/servers")).StatusCode);
    }
}
