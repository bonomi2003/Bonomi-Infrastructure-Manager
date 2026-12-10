using System.Globalization;

namespace Bonomi.BIM.Domain.Audit;

/// <summary>
/// Registro de auditoria append-only encadeado por hash (RNF012). Alterar ou remover um registro quebra a cadeia.
/// </summary>
public sealed record AuditEntry(
    Guid Id,
    long Sequence,
    string Actor,
    string Origin,
    string Action,
    string Target,
    string Result,
    string? Details,
    DateTimeOffset At,
    string PreviousHash,
    string Hash)
{
    public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";

    public static AuditEntry Create(AuditEntry? previous, string actor, string origin, string action, string target, string result, string? details, DateTimeOffset at)
    {
        var sequence = (previous?.Sequence ?? 0) + 1;
        var prevHash = previous?.Hash ?? GenesisHash;
        // timestamptz guarda microssegundos: o horário entra no hash já truncado, senão a cadeia não confere depois de lida.
        var utc = at.ToUniversalTime();
        utc = utc.AddTicks(-(utc.Ticks % 10));
        var entry = new AuditEntry(Guid.CreateVersion7(at), sequence, actor, origin, action, target, result, details, utc, prevHash, "");
        return entry with { Hash = entry.ComputeHash() };
    }

    public string ComputeHash() => Hashing.Sha256Hex(string.Join('\u001f',
        Id, Sequence.ToString(CultureInfo.InvariantCulture), Actor, Origin, Action, Target, Result, Details ?? "",
        At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), PreviousHash));

    public static bool VerifyChain(IEnumerable<AuditEntry> entries) => VerifyChain(entries, null);

    /// <summary>Verifica a partir de um registro já confiável (o do último checkpoint válido, SDD §26 D37).</summary>
    public static bool VerifyChain(IEnumerable<AuditEntry> entries, AuditEntry? anchor)
    {
        var prev = anchor;
        foreach (var e in entries.OrderBy(e => e.Sequence))
        {
            var expectedPrev = prev?.Hash ?? GenesisHash;
            var expectedSeq = (prev?.Sequence ?? 0) + 1;
            if (e.PreviousHash != expectedPrev || e.Sequence != expectedSeq || e.Hash != e.ComputeHash()) return false;
            prev = e;
        }
        return true;
    }
}
