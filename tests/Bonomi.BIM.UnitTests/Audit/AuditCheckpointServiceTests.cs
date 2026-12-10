using Bonomi.BIM.Application.Audit;
using Bonomi.BIM.Domain.Audit;
using Bonomi.BIM.UnitTests.Application;

namespace Bonomi.BIM.UnitTests.Audit;

/// <summary>Serviço de checkpoints da auditoria (R2, SDD §26, D36–D37).</summary>
[Trait("Req", "RNF012")]
public sealed class AuditCheckpointServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeSigner : IAuditSigner
    {
        public string KeyId => "k1";
        public string PublicKeyPem => "-----BEGIN PUBLIC KEY-----\nAAA\n-----END PUBLIC KEY-----";
        public string Sign(string payload) => "sig:" + payload.GetHashCode();
        public bool Verify(string payload, string signature, string keyId) => keyId == KeyId && signature == Sign(payload);
    }

    private sealed class Store : IAuditCheckpointStore
    {
        public List<AuditEntry> Entries { get; } = [];
        public List<AuditCheckpoint> Checkpoints { get; } = [];
        public List<AuditCheckpoint> Journal { get; } = [];
        public Task<IReadOnlyList<AuditEntry>> EntriesAsync(long afterSequence, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<AuditEntry>>(Entries.Where(e => e.Sequence > afterSequence).OrderBy(e => e.Sequence).ToList());
        public Task<AuditEntry?> EntryAsync(long sequence, CancellationToken ct) => Task.FromResult(Entries.FirstOrDefault(e => e.Sequence == sequence));
        public Task<AuditEntry?> HeadAsync(CancellationToken ct) => Task.FromResult(Entries.MaxBy(e => e.Sequence));
        public Task<IReadOnlyList<AuditCheckpoint>> CheckpointsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AuditCheckpoint>>(Checkpoints.OrderBy(c => c.Sequence).ToList());
        public Task AddAsync(AuditCheckpoint c, CancellationToken ct) { Checkpoints.Add(c); return Task.CompletedTask; }
        public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
        public Task AppendToJournalAsync(AuditCheckpoint c, CancellationToken ct) { Journal.Add(c); return Task.CompletedTask; }
        public Task<IReadOnlyList<AuditCheckpoint>> ReadJournalAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AuditCheckpoint>>(Journal.ToList());

        public void Add(int n, string actor = "u")
        {
            for (var i = 0; i < n; i++)
                Entries.Add(AuditEntry.Create(Entries.LastOrDefault(), actor, "o", "a", $"t/{Entries.Count}", "Success", null, Now.AddSeconds(Entries.Count)));
        }
    }

    private readonly Store _store = new();
    private readonly FakeClock _clock = new(Now);
    private AuditCheckpointService Sut => new(_store, new FakeSigner(), _clock);

    [Fact]
    public async Task Checkpoint_is_signed_stored_and_journaled_only_when_the_chain_grew()
    {
        Assert.Null(await Sut.CreateIfDueAsync(default));
        _store.Add(5);

        var c = await Sut.CreateIfDueAsync(default);

        Assert.NotNull(c);
        Assert.Equal(5, c.Sequence);
        Assert.Single(_store.Checkpoints);
        Assert.Single(_store.Journal);
        Assert.Null(await Sut.CreateIfDueAsync(default));
        _store.Add(1);
        Assert.Equal(6, (await Sut.CreateIfDueAsync(default))!.Sequence);
    }

    [Fact]
    public async Task Verify_reports_ok_and_then_the_rewrite()
    {
        _store.Add(6);
        await Sut.CreateIfDueAsync(default);
        _store.Add(2);

        var ok = await Sut.VerifyAsync(default);
        Assert.True(ok.ChainValid);
        Assert.True(ok.CheckpointsValid);
        Assert.Equal(8, ok.Entries);
        Assert.Equal(6, ok.LastCheckpoint!.Sequence);
        Assert.Equal("k1", ok.KeyId);

        var forged = new Store();
        forged.Add(8, actor: "invasor");
        _store.Entries.Clear();
        _store.Entries.AddRange(forged.Entries);
        var bad = await Sut.VerifyAsync(default);
        Assert.True(bad.ChainValid);
        Assert.False(bad.CheckpointsValid);
        Assert.NotNull(bad.Problem);
    }

    [Fact]
    public async Task Quick_check_trusts_the_last_valid_checkpoint_and_verifies_only_what_came_after()
    {
        _store.Add(10);
        await Sut.CreateIfDueAsync(default);
        _store.Add(3);
        Assert.True(await Sut.QuickVerifyAsync(default));

        _store.Entries[11] = _store.Entries[11] with { Details = "x" };
        Assert.False(await Sut.QuickVerifyAsync(default));
    }

    [Fact]
    public async Task Quick_check_without_checkpoint_verifies_everything()
    {
        _store.Add(4);
        Assert.True(await Sut.QuickVerifyAsync(default));
        _store.Entries[0] = _store.Entries[0] with { Actor = "x" };
        Assert.False(await Sut.QuickVerifyAsync(default));
    }

    [Fact]
    public async Task Export_has_the_public_key_and_all_checkpoints()
    {
        _store.Add(2);
        await Sut.CreateIfDueAsync(default);
        var e = await Sut.ExportAsync(default);
        Assert.Contains("PUBLIC KEY", e.PublicKeyPem);
        Assert.Equal("k1", e.KeyId);
        var item = Assert.Single(e.Items);
        Assert.Equal(2, item.Sequence);
        Assert.StartsWith("bim-audit-checkpoint|v1|2|", item.Payload);
    }
}
