using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bonomi.BIM.Contracts.Users;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Usuários e "Meus dados" (SDD §40).</summary>
[Trait("Category", "Security")]
public sealed class AccountApiTests(BimApiFactory f) : IClassFixture<BimApiFactory>
{
    private const string Password = "Us3r!Senha-Forte";
    private static string Email() => $"u-{Guid.NewGuid():N}@bim.test";

    private async Task<(UserDto User, HttpClient Client)> UserAsync(params string[] roles)
    {
        var admin = await f.CreateAdminClientAsync();
        var email = Email();
        var r = await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest(email, Password, roles, "Fulano"));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return ((await r.Content.ReadFromJsonAsync<UserDto>())!, await f.CreateClientForAsync(email, Password));
    }

    internal static async Task<string> EnrollAsync(HttpClient c)
    {
        var info = await c.PostAsJsonAsync("/api/v1/auth/manage/2fa", new { });
        var key = (await info.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sharedKey").GetString()!;
        var on = await c.PostAsJsonAsync("/api/v1/auth/manage/2fa", new { enable = true, twoFactorCode = Totp.Code(key, DateTimeOffset.UtcNow) });
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        return key;
    }

    private static async Task<HttpStatusCode> MeAsync(HttpClient c) => (await c.GetAsync("/api/v1/users/me")).StatusCode;

    [Fact]
    public async Task Admin_edits_name_and_roles_and_the_old_session_ends()
    {
        var admin = await f.CreateAdminClientAsync();
        var (user, client) = await UserAsync("Viewer");
        Assert.Equal("Fulano", user.DisplayName);

        var r = await admin.PutAsJsonAsync($"/api/v1/users/{user.Id}", new UpdateUserRequest("Beltrano", ["Approver"]));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var dto = (await r.Content.ReadFromJsonAsync<UserDto>())!;
        Assert.Equal("Beltrano", dto.DisplayName);
        Assert.Equal(["Approver"], dto.Roles);

        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(client));
        var again = await f.CreateClientForAsync(user.Email, Password);
        Assert.Contains("failover.approve", (await again.GetFromJsonAsync<CurrentUserDto>("/api/v1/users/me"))!.Permissions);
    }

    [Fact]
    public async Task Changing_only_the_name_keeps_the_session()
    {
        var admin = await f.CreateAdminClientAsync();
        var (user, client) = await UserAsync("Viewer");
        await admin.PutAsJsonAsync($"/api/v1/users/{user.Id}", new UpdateUserRequest("Outro", ["Viewer"]));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(client));
    }

    [Fact]
    public async Task Invalid_roles_are_refused_with_a_readable_message()
    {
        var admin = await f.CreateAdminClientAsync();
        var (user, _) = await UserAsync("Viewer");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/v1/users/{user.Id}", new UpdateUserRequest(null, ["Hacker"]))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/v1/users/{user.Id}", new UpdateUserRequest(null, []))).StatusCode);

        var weak = await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest(Email(), "curta", ["Viewer"]));
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Contains("12 caracteres", (await weak.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        var repeated = await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest(user.Email, Password, ["Viewer"]));
        Assert.Contains("já está em uso", (await repeated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Disabled_user_loses_the_session_and_the_login_until_enabled()
    {
        var admin = await f.CreateAdminClientAsync();
        var (user, client) = await UserAsync("Viewer");
        Assert.Equal(HttpStatusCode.OK, await MeAsync(client));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/users/{user.Id}/disable", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(client));
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.LoginAsync(user.Email, Password)).StatusCode);
        Assert.True((await admin.GetFromJsonAsync<List<UserDto>>("/api/v1/users"))!.Single(u => u.Id == user.Id).Disabled);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/users/{user.Id}/enable", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.LoginAsync(user.Email, Password)).StatusCode);
    }

    [Fact]
    public async Task Refresh_token_dies_with_the_session()
    {
        var admin = await f.CreateAdminClientAsync();
        var (user, _) = await UserAsync("Viewer");
        var refresh = (await (await f.LoginAsync(user.Email, Password)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refreshToken").GetString();
        await admin.PostAsync($"/api/v1/users/{user.Id}/disable", null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = refresh })).StatusCode);
    }

    [Fact]
    public async Task Admin_resets_password_and_mfa_of_another_user()
    {
        var admin = await f.CreateAdminClientAsync();
        var (user, client) = await UserAsync("Viewer");
        await EnrollAsync(client);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/v1/users/{user.Id}/password", new SetPasswordRequest("N0va!Senha-Forte"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/users/{user.Id}/mfa/reset", null)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await f.LoginAsync(user.Email, Password)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.LoginAsync(user.Email, "N0va!Senha-Forte")).StatusCode);
    }

    [Fact]
    public async Task Admin_routes_refuse_the_own_account_and_other_profiles()
    {
        var admin = await f.CreateAdminClientAsync();
        var me = (await admin.GetFromJsonAsync<CurrentUserDto>("/api/v1/users/me"))!;
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/v1/users/{me.Id}", new UpdateUserRequest(null, ["Viewer"]))).StatusCode);
        foreach (var a in new[] { "disable", "enable", "mfa/reset" })
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/users/{me.Id}/{a}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/v1/users/{me.Id}/password", new SetPasswordRequest(Password))).StatusCode);

        var (user, client) = await UserAsync("InfrastructureAdmin");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"/api/v1/users/{me.Id}/disable", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/v1/users/{user.Id}", new UpdateUserRequest(null, ["SuperAdmin"]))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync($"/api/v1/users/{Guid.NewGuid()}/disable", null)).StatusCode);
    }

    [Fact]
    public async Task User_changes_own_name_email_and_password()
    {
        var (user, client) = await UserAsync("Viewer");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync("/api/v1/users/me", new UpdateMeRequest("  Alcimar  "))).StatusCode);
        Assert.Equal("Alcimar", (await client.GetFromJsonAsync<CurrentUserDto>("/api/v1/users/me"))!.DisplayName);

        var mail = Email();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/v1/users/me/email", new ChangeEmailRequest(mail, "errada"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/users/me/email", new ChangeEmailRequest(BimApiFactory.AdminEmail, Password))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/users/me/email", new ChangeEmailRequest(mail, Password))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(client));
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.LoginAsync(user.Email, Password)).StatusCode);

        client = await f.CreateClientForAsync(mail, Password);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/v1/users/me/password", new ChangePasswordRequest("errada", "N0va!Senha-Forte"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/users/me/password", new ChangePasswordRequest(Password, "curta"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/users/me/password", new ChangePasswordRequest(Password, "N0va!Senha-Forte"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(client));
        Assert.Equal(HttpStatusCode.OK, (await f.LoginAsync(mail, "N0va!Senha-Forte")).StatusCode);

        var admin = await f.CreateAdminClientAsync();
        var audit = await admin.GetStringAsync("/api/v1/audit/export");
        Assert.Contains("user.email.change", audit);
        Assert.Contains("user.password.change", audit);
        Assert.DoesNotContain("N0va!Senha", audit);
    }

    [Fact]
    public async Task Wrong_current_password_locks_the_account_after_five_attempts()
    {
        var (_, client) = await UserAsync("Viewer");
        for (var i = 0; i < 5; i++)
            await client.PostAsJsonAsync("/api/v1/users/me/password", new ChangePasswordRequest("errada", "N0va!Senha-Forte"));
        var r = await client.PostAsJsonAsync("/api/v1/users/me/password", new ChangePasswordRequest(Password, "N0va!Senha-Forte"));
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Contains("bloqueada", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Totp_key_is_not_readable_or_replaceable_with_only_the_token()
    {
        var (user, client) = await UserAsync("Viewer");
        var key = await EnrollAsync(client);
        var withMfa = await f.CreateClientForAsync(user.Email, Password, Totp.Code(key, DateTimeOffset.UtcNow));

        foreach (var path in new[] { "/api/v1/auth/manage/2fa", "/api/v1/auth/manage/2fa/", "/API/v1/auth/Manage/2FA" })
        {
            var read = await withMfa.PostAsJsonAsync(path, new { });
            Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
            Assert.DoesNotContain("sharedKey", await read.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await withMfa.PostAsJsonAsync("/api/v1/auth/manage/2fa", new { resetSharedKey = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await withMfa.PostAsJsonAsync("/api/v1/auth/manage/info", new { newPassword = "N0va!Senha-Forte", oldPassword = Password })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await withMfa.PostAsJsonAsync("/api/v1/users/me/mfa/reset", new ResetMyMfaRequest(Password, "000000"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await withMfa.PostAsJsonAsync("/api/v1/users/me/mfa/reset", new ResetMyMfaRequest("errada", Totp.Code(key, DateTimeOffset.UtcNow)))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await withMfa.PostAsJsonAsync("/api/v1/users/me/mfa/reset", new ResetMyMfaRequest(Password, Totp.Code(key, DateTimeOffset.UtcNow)))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(withMfa));

        var fresh = await f.CreateClientForAsync(user.Email, Password);
        Assert.NotEqual(key, await EnrollAsync(fresh));
    }

    [Fact]
    public async Task Recovery_code_also_resets_the_own_mfa()
    {
        var (user, client) = await UserAsync("Viewer");
        var info = await client.PostAsJsonAsync("/api/v1/auth/manage/2fa", new { });
        var key = (await info.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sharedKey").GetString()!;
        var on = await client.PostAsJsonAsync("/api/v1/auth/manage/2fa", new { enable = true, twoFactorCode = Totp.Code(key, DateTimeOffset.UtcNow) });
        var recovery = (await on.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recoveryCodes")[0].GetString()!;
        var withMfa = await f.CreateClientForAsync(user.Email, Password, Totp.Code(key, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.NoContent, (await withMfa.PostAsJsonAsync("/api/v1/users/me/mfa/reset", new ResetMyMfaRequest(Password, recovery))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.LoginAsync(user.Email, Password)).StatusCode);
    }
}
