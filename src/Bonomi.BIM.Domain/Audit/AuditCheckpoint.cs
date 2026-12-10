using System.Globalization;

namespace Bonomi.BIM.Domain.Audit;

/// <summary>
/// Assinatura do topo da cadeia de auditoria (R2, SDD §26, D36). Sem a chave, que fica fora do Postgres, ninguém reescreve
/// a cadeia e mantém os checkpoints válidos.
/// </summary>
public sealed class AuditCheckpoint
{
    private AuditCheckpoint() { }

    public Guid Id { get; private set; }
    public long Sequence { get; private set; }
    public string EntryHash { get; private set; } = "";
    public DateTimeOffset EntryAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string KeyId { get; private set; } = "";
    public string Signature { get; private set; } = "";

    public string Payload => PayloadFor(Sequence, EntryHash, EntryAt);

    public static string PayloadFor(long sequence, string hash, DateTimeOffset at)
        => string.Create(CultureInfo.InvariantCulture, $"bim-audit-checkpoint|v1|{sequence}|{hash}|{at.UtcDateTime:O}");

    public static AuditCheckpoint Create(AuditEntry head, string keyId, DateTimeOffset now, Func<string, string> sign)
    {
        var c = new AuditCheckpoint
        {
            Id = Guid.CreateVersion7(now), Sequence = head.Sequence, EntryHash = head.Hash, EntryAt = head.At, CreatedAt = now, KeyId = keyId,
        };
        c.Signature = sign(c.Payload);
        return c;
    }

    /// <summary>Reconstrói um checkpoint lido do arquivo JSONL.</summary>
    public static AuditCheckpoint Restore(Guid id, long sequence, string entryHash, DateTimeOffset entryAt, DateTimeOffset createdAt, string keyId, string signature)
        => new() { Id = id, Sequence = sequence, EntryHash = entryHash, EntryAt = entryAt, CreatedAt = createdAt, KeyId = keyId, Signature = signature };

    public static bool IsDue(AuditEntry? head, AuditCheckpoint? last) => head is not null && (last is null || head.Sequence > last.Sequence);
}

public sealed record AuditVerification(bool ChainValid, bool CheckpointsValid, int Entries, int Checkpoints, AuditCheckpoint? LastCheckpoint, string? Problem);

/// <summary>Verificação completa (D37): cadeia, assinaturas, hash na sequência do checkpoint e banco × arquivo.</summary>
public static class AuditVerifier
{
    public static AuditVerification Verify(IReadOnlyList<AuditEntry> entries, IReadOnlyList<AuditCheckpoint> checkpoints,
        IReadOnlyList<AuditCheckpoint> fileCheckpoints, Func<string, string, string, bool> verifySignature)
    {
        var ordered = entries.OrderBy(e => e.Sequence).ToList();
        var bySeq = ordered.ToDictionary(e => e.Sequence);
        string? problem = null;

        AuditEntry? prev = null;
        var chainValid = true;
        foreach (var e in ordered)
        {
            if (e.PreviousHash != (prev?.Hash ?? AuditEntry.GenesisHash) || e.Sequence != (prev?.Sequence ?? 0) + 1 || e.Hash != e.ComputeHash())
            {
                chainValid = false;
                problem = $"A cadeia quebra na sequência {e.Sequence}: o registro foi alterado, removido ou inserido fora de ordem.";
                break;
            }
            prev = e;
        }

        var cps = checkpoints.OrderBy(c => c.Sequence).ToList();
        var cpValid = true;
        AuditCheckpoint? lastValid = null;
        foreach (var c in cps)
        {
            string? p = null;
            if (!verifySignature(c.Payload, c.Signature, c.KeyId)) p = $"O checkpoint da sequência {c.Sequence} tem assinatura inválida.";
            else if (!bySeq.TryGetValue(c.Sequence, out var e)) p = $"O registro da sequência {c.Sequence}, assinado num checkpoint, não existe mais.";
            else if (e.Hash != c.EntryHash) p = $"O registro da sequência {c.Sequence} não confere com o checkpoint assinado: a cadeia foi reescrita.";
            if (p is not null) { cpValid = false; problem ??= p; break; }
            lastValid = c;
        }

        if (cpValid)
        {
            var inDb = cps.Select(c => (c.Sequence, c.EntryHash, c.Signature)).ToHashSet();
            var missing = fileCheckpoints.Where(f => !inDb.Contains((f.Sequence, f.EntryHash, f.Signature))).OrderBy(f => f.Sequence).FirstOrDefault();
            if (missing is not null)
            {
                cpValid = false;
                problem ??= $"O checkpoint da sequência {missing.Sequence} está no arquivo de checkpoints, mas sumiu ou mudou no banco.";
            }
        }

        return new AuditVerification(chainValid, cpValid, ordered.Count, cps.Count, lastValid, problem);
    }
}
