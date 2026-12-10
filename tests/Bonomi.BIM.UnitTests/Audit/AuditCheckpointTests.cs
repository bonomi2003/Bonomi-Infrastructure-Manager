using System.Security.Cryptography;
using System.Text;
using Bonomi.BIM.Domain.Audit;

namespace Bonomi.BIM.UnitTests.Audit;

/// <summary>Checkpoint assinado da auditoria (R2, SDD §26, D36–D37).</summary>
[Trait("Req", "RNF012")]
public sealed class AuditCheckpointTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly ECDsa OtherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private const string KeyId = "chave-1";

    private static string Sign(ECDsa key, string payload) => Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256));
    private static bool Verify(string payload, string signature, string keyId)
        => keyId == KeyId && Key.VerifyData(Encoding.UTF8.GetBytes(payload), Convert.FromBase64String(signature), HashAlgorithmName.SHA256);

    private static List<AuditEntry> Chain(int n, string actor = "user-1")
    {
        var list = new List<AuditEntry>();
        for (var i = 0; i < n; i++)
            list.Add(AuditEntry.Create(list.LastOrDefault(), actor, "10.0.0.1", "server.register", $"server/{i}", "Success", null, Now.AddSeconds(i)));
        return list;
    }

    private static AuditCheckpoint Checkpoint(AuditEntry e, ECDsa? key = null)
        => AuditCheckpoint.Create(e, KeyId, Now.AddHours(1), p => Sign(key ?? Key, p));

    [Fact]
    public void Payload_is_stable_and_names_sequence_hash_and_time()
    {
        var e = Chain(3)[^1];
        var c = Checkpoint(e);

        Assert.Equal($"bim-audit-checkpoint|v1|3|{e.Hash}|{e.At.UtcDateTime:O}", c.Payload);
        Assert.Equal(3, c.Sequence);
        Assert.Equal(e.Hash, c.EntryHash);
        Assert.True(Verify(c.Payload, c.Signature, c.KeyId));
    }

    [Fact]
    public void Intact_chain_with_checkpoints_verifies()
    {
        var chain = Chain(10);
        var cps = new[] { Checkpoint(chain[3]), Checkpoint(chain[9]) };

        var r = AuditVerifier.Verify(chain, cps, cps, Verify);

        Assert.True(r.ChainValid);
        Assert.True(r.CheckpointsValid);
        Assert.Null(r.Problem);
        Assert.Equal(10, r.LastCheckpoint!.Sequence);
    }

    [Fact]
    public void Rewritten_chain_without_the_key_is_caught_by_the_checkpoint()
    {
        var chain = Chain(10);
        var cps = new[] { Checkpoint(chain[5]) };
        // Quem tem acesso ao banco reescreve tudo com outro ator e recalcula os hashes: a cadeia fecha, mas o checkpoint não.
        var forged = Chain(10, actor: "invasor");

        var r = AuditVerifier.Verify(forged, cps, cps, Verify);

        Assert.True(r.ChainValid);
        Assert.False(r.CheckpointsValid);
        Assert.Contains("sequência 6", r.Problem);
    }

    [Fact]
    public void Checkpoint_signed_with_another_key_is_rejected()
    {
        var chain = Chain(4);
        var cps = new[] { Checkpoint(chain[3], OtherKey) };

        var r = AuditVerifier.Verify(chain, cps, cps, Verify);

        Assert.False(r.CheckpointsValid);
        Assert.Contains("assinatura", r.Problem);
    }

    [Fact]
    public void Checkpoint_deleted_from_the_database_shows_against_the_file()
    {
        var chain = Chain(8);
        var file = new[] { Checkpoint(chain[2]), Checkpoint(chain[7]) };

        var r = AuditVerifier.Verify(chain, [file[0]], file, Verify);

        Assert.False(r.CheckpointsValid);
        Assert.Contains("arquivo", r.Problem);
    }

    [Fact]
    public void Tampered_entry_breaks_the_chain()
    {
        var chain = Chain(5);
        chain[2] = chain[2] with { Details = "alterado" };

        var r = AuditVerifier.Verify(chain, [], [], Verify);

        Assert.False(r.ChainValid);
        Assert.Contains("sequência 3", r.Problem);
    }

    [Fact]
    public void Segment_after_a_checkpoint_verifies_alone()
    {
        var chain = Chain(10);
        var anchor = chain[5];

        Assert.True(AuditEntry.VerifyChain(chain.Skip(6), anchor));
        Assert.False(AuditEntry.VerifyChain(chain.Skip(7), anchor));
        var tampered = chain.Skip(6).Select((e, i) => i == 1 ? e with { Actor = "x" } : e);
        Assert.False(AuditEntry.VerifyChain(tampered, anchor));
    }

    [Fact]
    public void Due_only_when_the_chain_grew()
    {
        var chain = Chain(4);
        var last = Checkpoint(chain[3]);

        Assert.True(AuditCheckpoint.IsDue(chain[3], null));
        Assert.False(AuditCheckpoint.IsDue(chain[3], last));
        Assert.True(AuditCheckpoint.IsDue(AuditEntry.Create(chain[3], "u", "o", "a", "t", "Success", null, Now.AddMinutes(5)), last));
        Assert.False(AuditCheckpoint.IsDue(null, null));
    }
}
