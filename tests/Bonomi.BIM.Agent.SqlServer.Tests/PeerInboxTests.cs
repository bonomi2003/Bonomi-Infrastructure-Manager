using System.Security.Cryptography;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>Receptor do envio direto entre agentes (SDD §23.3): autorização e gravação atômica na pasta de entrada.</summary>
[Trait("Req", "RF085")]
public sealed class PeerInboxTests : IDisposable
{
    private readonly string _inbox = Files.TempDir();
    private static readonly Guid Group = Guid.NewGuid();
    private static readonly Guid PrimaryAgent = Guid.NewGuid();
    private const string Thumb = "AABBCC";
    private List<SyncAssignment> _assignments = [Secondary()];

    public void Dispose() { try { Directory.Delete(_inbox, true); } catch (IOException) { } }

    private static SyncAssignment Secondary(long generation = 3, string role = "Secondary")
        => new(Group, "LAB", role, ["LabDb"], [], false, 10, generation, "sql01:1433",
            AllowedSenders: [new PeerSender(PrimaryAgent, Thumb)]);

    private PeerInbox Inbox() => new(() => _assignments, _inbox);

    private static (BackupManifest Manifest, byte[] Bytes) Backup(string file = "LabDb_LOG_1.trn", string database = "LabDb")
    {
        var bytes = RandomNumberGenerator.GetBytes(300_000);
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return (new BackupManifest(1, database, "TransactionLog", file, bytes.Length, sha, Guid.NewGuid(), 100, 200, 50, Guid.NewGuid(),
            DateTimeOffset.UtcNow.AddSeconds(-5), DateTimeOffset.UtcNow), bytes);
    }

    private Task ReceiveAsync((BackupManifest Manifest, byte[] Bytes) b, long generation = 3, Guid? agent = null, string thumb = Thumb)
        => Inbox().ReceiveAsync(new PeerShipHeader(Group, generation, b.Manifest), new MemoryStream(b.Bytes), agent ?? PrimaryAgent, thumb, default);

    [Fact]
    public async Task Writes_the_file_then_the_manifest_in_the_layout_the_restore_worker_reads()
    {
        var b = Backup();
        await ReceiveAsync(b);

        var dir = Path.Combine(_inbox, "LabDb");
        Assert.Equal(b.Bytes, await File.ReadAllBytesAsync(Path.Combine(dir, b.Manifest.FileName)));
        var manifest = await BackupManifest.TryReadAsync(Path.Combine(dir, b.Manifest.FileName + BackupManifest.Extension), default);
        Assert.Equal(b.Manifest.Sha256, manifest!.Sha256);
        Assert.Empty(Directory.GetFiles(dir, "*.partial"));
        Assert.True(await Inbox().HasAsync(Group, 3, "LabDb", b.Manifest.FileName, b.Manifest.Sha256, PrimaryAgent, Thumb, default));
    }

    [Fact]
    public async Task Corrupted_transfer_is_discarded()
    {
        var b = Backup();
        b.Bytes[10] ^= 0xFF;
        var ex = await Assert.ThrowsAsync<PeerRejectedException>(() => ReceiveAsync(b));
        Assert.Contains("SHA-256", ex.Message);
        var dir = Path.Combine(_inbox, "LabDb");
        Assert.Empty(Directory.Exists(dir) ? Directory.GetFiles(dir) : []);
    }

    [Fact]
    public async Task Truncated_transfer_is_discarded()
    {
        var b = Backup();
        var ex = await Assert.ThrowsAsync<PeerRejectedException>(() => ReceiveAsync((b.Manifest, b.Bytes[..1000])));
        Assert.Contains("tamanho", ex.Message);
    }

    [Fact]
    public async Task Only_the_pinned_primary_agent_may_send()
    {
        await Assert.ThrowsAsync<PeerRejectedException>(() => ReceiveAsync(Backup(), thumb: "OUTRO"));
        await Assert.ThrowsAsync<PeerRejectedException>(() => ReceiveAsync(Backup(), agent: Guid.NewGuid()));
    }

    [Fact]
    public async Task Former_primary_with_an_older_generation_is_refused()
    {
        // D16: antigo primário isolado não entrega nada depois do failover.
        var ex = await Assert.ThrowsAsync<PeerRejectedException>(() => ReceiveAsync(Backup(), generation: 2));
        Assert.Contains("geração", ex.Message);
    }

    [Fact]
    public async Task Only_a_secondary_of_the_group_receives()
    {
        _assignments = [Secondary(role: "Primary")];
        await Assert.ThrowsAsync<PeerRejectedException>(() => ReceiveAsync(Backup()));
        _assignments = [];
        await Assert.ThrowsAsync<PeerRejectedException>(() => ReceiveAsync(Backup()));
    }

    [Theory]
    [InlineData("../evil.trn", "LabDb")]
    [InlineData("sub/evil.trn", "LabDb")]
    [InlineData("ok.trn", "OutroBanco")]
    [InlineData("ok.trn", "../LabDb")]
    public async Task Names_outside_the_group_or_with_paths_are_refused(string file, string database)
        => await Assert.ThrowsAsync<PeerRejectedException>(() => ReceiveAsync(Backup(file, database)));

    [Fact]
    public async Task Has_is_false_for_a_missing_or_different_file()
    {
        var b = Backup();
        Assert.False(await Inbox().HasAsync(Group, 3, "LabDb", b.Manifest.FileName, b.Manifest.Sha256, PrimaryAgent, Thumb, default));
        await ReceiveAsync(b);
        Assert.False(await Inbox().HasAsync(Group, 3, "LabDb", b.Manifest.FileName, "00", PrimaryAgent, Thumb, default));
        await Assert.ThrowsAsync<PeerRejectedException>(() => Inbox().HasAsync(Group, 3, "LabDb", b.Manifest.FileName, b.Manifest.Sha256, PrimaryAgent, "X", default));
    }
}
