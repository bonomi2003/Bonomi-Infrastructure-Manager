using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bonomi.BIM.Application.Audit;
using Bonomi.BIM.Domain.Audit;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bonomi.BIM.Infrastructure.Audit;

/// <summary>
/// Chave ECDSA P-256 em arquivo PEM fora do Postgres (SDD §26, D36). Gerada na primeira vez, com permissão 600 no Linux.
/// O KeyId são os 16 primeiros hex do SHA-256 da chave pública.
/// </summary>
public sealed class EcdsaAuditSigner : IAuditSigner, IDisposable
{
    public const string KeyFile = "audit-checkpoint-key.pem";
    private readonly ECDsa _key;

    public EcdsaAuditSigner(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, KeyFile);
        _key = ECDsa.Create();
        if (File.Exists(path)) _key.ImportFromPem(File.ReadAllText(path));
        else
        {
            _key.GenerateKey(ECCurve.NamedCurves.nistP256);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, _key.ExportPkcs8PrivateKeyPem());
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, path);
        }
        var spki = _key.ExportSubjectPublicKeyInfo();
        KeyId = Convert.ToHexStringLower(SHA256.HashData(spki))[..16];
        PublicKeyPem = _key.ExportSubjectPublicKeyInfoPem();
    }

    public string KeyId { get; }
    public string PublicKeyPem { get; }

    public string Sign(string payload) => Convert.ToBase64String(_key.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256));

    public bool Verify(string payload, string signature, string keyId)
    {
        if (keyId != KeyId) return false;
        try { return _key.VerifyData(Encoding.UTF8.GetBytes(payload), Convert.FromBase64String(signature), HashAlgorithmName.SHA256); }
        catch (FormatException) { return false; }
    }

    public void Dispose() => _key.Dispose();
}

/// <summary>Registros e checkpoints no Postgres; cópia de cada checkpoint em checkpoints.jsonl (só acréscimo).</summary>
internal sealed class AuditCheckpointStore(BimDbContext db, AuditCheckpointJournal journal) : IAuditCheckpointStore
{
    public async Task<AuditEntry?> HeadAsync(CancellationToken ct) => await db.AuditLogs.AsNoTracking().OrderByDescending(a => a.Sequence).FirstOrDefaultAsync(ct);
    public async Task<AuditEntry?> EntryAsync(long sequence, CancellationToken ct) => await db.AuditLogs.AsNoTracking().FirstOrDefaultAsync(a => a.Sequence == sequence, ct);
    public async Task<IReadOnlyList<AuditEntry>> EntriesAsync(long afterSequence, CancellationToken ct)
        => await db.AuditLogs.AsNoTracking().Where(a => a.Sequence > afterSequence).OrderBy(a => a.Sequence).ToListAsync(ct);
    public async Task<IReadOnlyList<AuditCheckpoint>> CheckpointsAsync(CancellationToken ct)
        => await db.AuditCheckpoints.AsNoTracking().OrderBy(c => c.Sequence).ToListAsync(ct);
    public async Task AddAsync(AuditCheckpoint checkpoint, CancellationToken ct) => await db.AuditCheckpoints.AddAsync(checkpoint, ct);
    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
    public Task AppendToJournalAsync(AuditCheckpoint checkpoint, CancellationToken ct) => journal.AppendAsync(checkpoint, ct);
    public Task<IReadOnlyList<AuditCheckpoint>> ReadJournalAsync(CancellationToken ct) => journal.ReadAsync(ct);
}

public sealed class AuditCheckpointJournal(string directory)
{
    public const string FileName = "checkpoints.jsonl";
    private static readonly SemaphoreSlim Lock = new(1, 1);
    private string PathName => System.IO.Path.Combine(directory, FileName);

    private sealed record Line(Guid Id, long Sequence, string EntryHash, DateTimeOffset EntryAt, DateTimeOffset CreatedAt, string KeyId, string Signature);

    public async Task AppendAsync(AuditCheckpoint c, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var json = JsonSerializer.Serialize(new Line(c.Id, c.Sequence, c.EntryHash, c.EntryAt, c.CreatedAt, c.KeyId, c.Signature));
        await Lock.WaitAsync(ct);
        try { await File.AppendAllTextAsync(PathName, json + "\n", ct); }
        finally { Lock.Release(); }
    }

    public async Task<IReadOnlyList<AuditCheckpoint>> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(PathName)) return [];
        var list = new List<AuditCheckpoint>();
        foreach (var raw in await File.ReadAllLinesAsync(PathName, ct))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            Line? l;
            try { l = JsonSerializer.Deserialize<Line>(raw); } catch (JsonException) { continue; }
            if (l is not null) list.Add(AuditCheckpoint.Restore(l.Id, l.Sequence, l.EntryHash, l.EntryAt, l.CreatedAt, l.KeyId, l.Signature));
        }
        return list;
    }
}
