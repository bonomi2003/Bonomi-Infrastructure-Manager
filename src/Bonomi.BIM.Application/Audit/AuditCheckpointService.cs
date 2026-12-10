using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Domain.Audit;

namespace Bonomi.BIM.Application.Audit;

/// <summary>Chave que assina os checkpoints. Fica fora do Postgres (SDD §26, D36).</summary>
public interface IAuditSigner
{
    string KeyId { get; }
    string PublicKeyPem { get; }
    string Sign(string payload);
    bool Verify(string payload, string signature, string keyId);
}

/// <summary>Registros e checkpoints no banco, mais o arquivo JSONL só de acréscimo.</summary>
public interface IAuditCheckpointStore
{
    Task<AuditEntry?> HeadAsync(CancellationToken ct);
    Task<AuditEntry?> EntryAsync(long sequence, CancellationToken ct);
    Task<IReadOnlyList<AuditEntry>> EntriesAsync(long afterSequence, CancellationToken ct);
    Task<IReadOnlyList<AuditCheckpoint>> CheckpointsAsync(CancellationToken ct);
    Task AddAsync(AuditCheckpoint checkpoint, CancellationToken ct);
    Task SaveChangesAsync(CancellationToken ct);
    Task AppendToJournalAsync(AuditCheckpoint checkpoint, CancellationToken ct);
    Task<IReadOnlyList<AuditCheckpoint>> ReadJournalAsync(CancellationToken ct);
}

public sealed record AuditCheckpointDto(long Sequence, string EntryHash, DateTimeOffset EntryAt, DateTimeOffset CreatedAt, string KeyId, string Signature, string Payload);

public sealed record AuditVerificationDto(
    bool ChainValid, bool CheckpointsValid, int Entries, int Checkpoints, AuditCheckpointDto? LastCheckpoint, string KeyId, string? Problem, DateTimeOffset CheckedAt);

public sealed record AuditCheckpointExport(string KeyId, string PublicKeyPem, IReadOnlyList<AuditCheckpointDto> Items);

/// <summary>Checkpoint assinado da auditoria (R2, SDD §26, D36–D37).</summary>
public sealed class AuditCheckpointService(IAuditCheckpointStore store, IAuditSigner signer, IClock clock)
{
    public async Task<AuditCheckpoint?> CreateIfDueAsync(CancellationToken ct)
    {
        var head = await store.HeadAsync(ct);
        var last = (await store.CheckpointsAsync(ct)).LastOrDefault();
        if (!AuditCheckpoint.IsDue(head, last)) return null;
        var c = AuditCheckpoint.Create(head!, signer.KeyId, clock.UtcNow, signer.Sign);
        // Primeiro o arquivo: se o banco falhar depois, a verificação aponta a diferença em vez de perder o checkpoint.
        await store.AppendToJournalAsync(c, ct);
        await store.AddAsync(c, ct);
        await store.SaveChangesAsync(ct);
        return c;
    }

    public async Task<AuditVerificationDto> VerifyAsync(CancellationToken ct)
    {
        var r = AuditVerifier.Verify(await store.EntriesAsync(0, ct), await store.CheckpointsAsync(ct), await store.ReadJournalAsync(ct), signer.Verify);
        return new AuditVerificationDto(r.ChainValid, r.CheckpointsValid, r.Entries, r.Checkpoints, r.LastCheckpoint is { } c ? Dto(c) : null,
            signer.KeyId, r.Problem, clock.UtcNow);
    }

    /// <summary>Verificação da listagem (D37): parte do último checkpoint com assinatura e hash conferidos.</summary>
    public async Task<bool> QuickVerifyAsync(CancellationToken ct)
    {
        AuditEntry? anchor = null;
        foreach (var c in (await store.CheckpointsAsync(ct)).Reverse())
        {
            if (!signer.Verify(c.Payload, c.Signature, c.KeyId)) continue;
            var e = await store.EntryAsync(c.Sequence, ct);
            if (e is not null && e.Hash == c.EntryHash && e.Hash == e.ComputeHash()) { anchor = e; break; }
        }
        return AuditEntry.VerifyChain(await store.EntriesAsync(anchor?.Sequence ?? 0, ct), anchor);
    }

    public async Task<AuditCheckpointExport> ExportAsync(CancellationToken ct)
        => new(signer.KeyId, signer.PublicKeyPem, (await store.CheckpointsAsync(ct)).Select(Dto).ToList());

    private static AuditCheckpointDto Dto(AuditCheckpoint c) => new(c.Sequence, c.EntryHash, c.EntryAt, c.CreatedAt, c.KeyId, c.Signature, c.Payload);
}
