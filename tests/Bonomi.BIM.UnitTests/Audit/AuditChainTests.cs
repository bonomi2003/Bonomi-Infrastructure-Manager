using Bonomi.BIM.Domain.Audit;

namespace Bonomi.BIM.UnitTests.Audit;

[Trait("Req", "RNF012")]
public class AuditChainTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static List<AuditEntry> Chain(int n)
    {
        var list = new List<AuditEntry>();
        for (var i = 0; i < n; i++)
            list.Add(AuditEntry.Create(list.LastOrDefault(), "user-1", "10.0.0.1", "server.register", $"server/{i}", "Success", null, Now.AddSeconds(i)));
        return list;
    }

    [Fact]
    public void Entries_are_linked_by_hash()
    {
        var chain = Chain(3);
        Assert.Equal(AuditEntry.GenesisHash, chain[0].PreviousHash);
        Assert.Equal(chain[0].Hash, chain[1].PreviousHash);
        Assert.Equal(1, chain[0].Sequence);
        Assert.Equal(3, chain[2].Sequence);
        Assert.True(AuditEntry.VerifyChain(chain));
    }

    [Fact]
    public void Timestamp_keeps_only_microseconds_so_the_hash_survives_postgresql()
    {
        var at = Now.AddTicks(1234567); // 123,4567 ms: o último dígito (100 ns) não cabe em timestamptz
        var e = AuditEntry.Create(null, "u", "o", "a", "t", "Success", null, at);
        var roundTripped = e with { At = new DateTimeOffset(e.At.Ticks - e.At.Ticks % 10, TimeSpan.Zero) };

        Assert.Equal(0, e.At.Ticks % 10);
        Assert.True(AuditEntry.VerifyChain([roundTripped]));
    }

    [Fact]
    public void Tampering_is_detected()
    {
        var chain = Chain(3);
        var tampered = chain[1] with { Action = "server.delete" };
        Assert.False(AuditEntry.VerifyChain(new[] { chain[0], tampered, chain[2] }));
    }

    [Fact]
    public void Removing_an_entry_is_detected()
    {
        var chain = Chain(3);
        Assert.False(AuditEntry.VerifyChain(new[] { chain[0], chain[2] }));
    }
}
