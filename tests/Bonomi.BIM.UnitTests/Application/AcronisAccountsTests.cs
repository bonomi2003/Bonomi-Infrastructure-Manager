using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Acronis;
using Bonomi.BIM.Contracts.Acronis;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Acronis;
using Bonomi.BIM.Domain.Alerts;

namespace Bonomi.BIM.UnitTests.Application;

/// <summary>SDD §32: várias contas do Acronis (D61–D64).</summary>
[Trait("Module", "MOD-07")]
public class AcronisAccountsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private static readonly Actor Ops = new("ops@bonomi", "10.0.0.9");
    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _servers = new();
    private readonly InMemoryAcronisRepository _repo = new();
    private readonly FakeAcronisClient _client = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly AcronisService _sut;

    public AcronisAccountsTests() => _sut = new AcronisService(_repo, _client, _servers, new FakeSecretProtector(), _audit, _clock);

    private static AcronisResourceStatus Machine(string id, string name, string status = "ok", double hours = 2) => new(id, name, status, "Diário",
        [new AcronisPolicyStatus("policy.backup.machine", Now.AddHours(-hours), Now.AddHours(-hours), Now.AddHours(1))]);

    private static SaveAcronisAccountRequest Account(string name, string client, string? secret = "segredo") =>
        new(name, true, "https://br01-cloud.acronis.com", client, null, secret);

    [Fact, Trait("Req", "RF071")]
    public void Account_name_is_required_and_limited_and_new_accounts_get_their_own_id()
    {
        Assert.Throws<DomainException>(() => AcronisIntegration.CreateAccount(" ", "https://x.acronis.com", "c", null, "s", true, Now));
        Assert.Throws<DomainException>(() => AcronisIntegration.CreateAccount(new string('a', 81), "https://x.acronis.com", "c", null, "s", true, Now));
        var a = AcronisIntegration.CreateAccount("  Cliente X ", "https://x.acronis.com", "c", null, "s", true, Now);
        Assert.Equal("Cliente X", a.Name);
        Assert.NotEqual(AcronisIntegration.SingletonId, a.Id);
        Assert.Equal("Acronis", AcronisIntegration.Create("https://x.acronis.com", "c", null, "s", true, Now).Name);
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Two_accounts_sync_separately_and_same_external_id_does_not_mix()
    {
        var bonomi = await _sut.CreateAccountAsync(Account("Bonomi", "client-a"), Ops, default);
        var cliente = await _sut.CreateAccountAsync(Account("Cliente X", "client-b"), Ops, default);
        _client.ByClient["client-a"] = [Machine("m1", "SRV-1"), Machine("m2", "SRV-2")];
        _client.ByClient["client-b"] = [Machine("m1", "OUTRA-MAQUINA")];

        Assert.Equal(2, (await _sut.SyncAccountAsync(bonomi.Id, default)).Added);
        Assert.Equal(1, (await _sut.SyncAccountAsync(cliente.Id, default)).Added);

        var list = await _sut.ListWorkloadsAsync(default);
        Assert.Equal(3, list.Count);
        var other = list.Single(w => w.Name == "OUTRA-MAQUINA");
        Assert.Equal(cliente.Id, other.IntegrationId);
        Assert.Equal("Cliente X", other.IntegrationName);
        Assert.Equal("Bonomi", list.Single(w => w.Name == "SRV-1").IntegrationName);

        // A conta B perde a máquina: só ela é marcada como removida.
        _client.ByClient["client-b"] = [];
        var r = await _sut.SyncAccountAsync(cliente.Id, default);
        Assert.Equal((0, 1), (r.Added, r.Removed));
        list = await _sut.ListWorkloadsAsync(default);
        Assert.True(list.Single(w => w.Name == "OUTRA-MAQUINA").Removed);
        Assert.False(list.Single(w => w.Name == "SRV-1").Removed);

        var accounts = await _sut.ListAccountsAsync(default);
        Assert.Equal(["Bonomi", "Cliente X"], accounts.Select(a => a.Name));
        Assert.Equal(2, accounts[0].Machines);
        Assert.Equal(0, accounts[1].Machines);
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Duplicate_name_is_refused_delete_removes_machines_and_audit_has_no_secret()
    {
        var a = await _sut.CreateAccountAsync(Account("Bonomi", "client-a", "SEGREDO-A"), Ops, default);
        await Assert.ThrowsAsync<ConflictException>(() => _sut.CreateAccountAsync(Account("bonomi", "client-z"), Ops, default));
        var b = await _sut.CreateAccountAsync(Account("Cliente X", "client-b"), Ops, default);
        await Assert.ThrowsAsync<ConflictException>(() => _sut.UpdateAccountAsync(b.Id, Account("BONOMI", "client-b", null), Ops, default));

        // Segredo nulo mantém o atual.
        var updated = await _sut.UpdateAccountAsync(a.Id, Account("Bonomi Sistemas", "client-a2", null), Ops, default);
        Assert.Equal("Bonomi Sistemas", updated.Name);
        Assert.True(updated.SecretConfigured);
        Assert.Equal("enc:SEGREDO-A", _repo.Integrations.Single(i => i.Id == a.Id).ProtectedSecret);

        _client.ByClient["client-b"] = [Machine("x", "X1"), Machine("y", "Y1")];
        await _sut.SyncAccountAsync(b.Id, default);
        await _sut.DeleteAccountAsync(b.Id, Ops, default);
        Assert.Single(await _sut.ListAccountsAsync(default));
        Assert.Empty(_repo.Workloads);
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.SyncAccountAsync(b.Id, default));

        Assert.Contains(_audit.Entries, e => e.Action == "acronis.account.create");
        Assert.Contains(_audit.Entries, e => e.Action == "acronis.account.update");
        Assert.Contains(_audit.Entries, e => e.Action == "acronis.account.delete" && (e.Details ?? "").Contains("2 máquina"));
        Assert.DoesNotContain(_audit.Entries, e => (e.Details ?? "").Contains("SEGREDO-A"));
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Legacy_routes_keep_working_on_the_original_account()
    {
        await _sut.SaveAsync(new SaveAcronisIntegrationRequest(true, "https://br01-cloud.acronis.com", "client-old", null, "s"), Ops, default);
        var extra = await _sut.CreateAccountAsync(Account("Cliente X", "client-b"), Ops, default);
        _client.ByClient["client-old"] = [Machine("o", "OLD")];
        _client.ByClient["client-b"] = [Machine("n", "NEW")];

        var r = await _sut.SyncAsync(default);
        Assert.Equal(1, r.Machines);
        Assert.Equal("client-old", _client.Calls.Single().ClientId);
        Assert.Equal("Acronis", (await _sut.ListAccountsAsync(default)).Single(a => a.Id == AcronisIntegration.SingletonId).Name);
        Assert.True((await _sut.GetAsync(default)).Configured);
        Assert.NotEqual(AcronisIntegration.SingletonId, extra.Id);
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Automatic_sync_is_due_per_account()
    {
        var a = await _sut.CreateAccountAsync(Account("A", "client-a"), Ops, default);
        var b = await _sut.CreateAccountAsync(Account("B", "client-b"), Ops, default);
        await _sut.SyncAccountAsync(a.Id, default);
        _client.Calls.Clear();

        _clock.UtcNow = Now.AddMinutes(5);
        var results = await _sut.SyncDueAccountsAsync(TimeSpan.FromMinutes(10), default);
        Assert.Single(results);
        Assert.Equal("client-b", _client.Calls.Single().ClientId);

        await _sut.UpdateAccountAsync(b.Id, Account("B", "client-b", null) with { Enabled = false }, Ops, default);
        _clock.UtcNow = Now.AddMinutes(30);
        _client.Calls.Clear();
        await _sut.SyncDueAccountsAsync(TimeSpan.FromMinutes(10), default);
        Assert.Equal("client-a", _client.Calls.Single().ClientId);
    }

    [Fact, Trait("Req", "RF071")]
    public async Task Alerts_are_per_account_and_name_the_account_when_there_are_several()
    {
        await _sut.SaveAsync(new SaveAcronisIntegrationRequest(true, "https://br01-cloud.acronis.com", "client-old", null, "s"), Ops, default);
        var extra = await _sut.CreateAccountAsync(Account("Cliente X", "client-b"), Ops, default);
        _client.ByClient["client-old"] = [Machine("o", "OLD", "ok", 1)];
        _client.ByClient["client-b"] = [Machine("n", "NEW", "error", 1)];
        await _sut.SyncAsync(default);
        await _sut.SyncAccountAsync(extra.Id, default);

        var obs = await AcronisService.ObserveAsync(_repo, [], Now, default);
        var syncs = obs.Where(o => o.Key.RuleKey == AlertRule.Keys.AcronisSync).ToList();
        Assert.Equal(["integration/acronis", $"integration/acronis/{extra.Id}"], syncs.Select(o => o.Key.Resource).Order());
        Assert.Contains(syncs, o => o.RootName == "Acronis Cliente X");
        var status = obs.Single(o => o.Key.RuleKey == AlertRule.Keys.AcronisStatus && o.Value == 2);
        Assert.Contains("Cliente X", status.Message);
        Assert.Contains("NEW", status.Message);
    }
}
