using System.Security.Cryptography;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Agent.SqlServer.Sync;

/// <summary>Cabeçalho de uma entrega direta: grupo, geração de quem envia e o manifesto do arquivo (SDD §23.3).</summary>
public sealed record PeerShipHeader(Guid GroupId, long Generation, BackupManifest Manifest);

/// <summary>Entrega recusada pelo receptor; a mensagem volta ao primário.</summary>
public sealed class PeerRejectedException(string message) : Exception(message);

/// <summary>
/// Receptor do envio direto entre agentes (SDD §23). Aceita só o agente do primário da geração atual, fixado pelo BIM
/// (thumbprint vigente), e só os bancos do grupo. Grava como a pasta de entrega: <c>.partial</c>, tamanho e SHA-256
/// conferidos, rename e manifesto por último. O <see cref="RestoreWorker"/> lê a mesma pasta, sem mudança.
/// </summary>
public sealed class PeerInbox(Func<IReadOnlyList<SyncAssignment>> assignments, string inboxRoot)
{
    public const int MaxFileNameLength = 200;

    public Task<bool> HasAsync(Guid groupId, long generation, string database, string fileName, string sha256, Guid senderAgentId,
        string senderThumbprint, CancellationToken ct)
    {
        Authorize(groupId, generation, database, fileName, senderAgentId, senderThumbprint);
        var final = FinalPath(database, fileName);
        return HasManifestAsync(final, sha256, ct);
    }

    /// <summary>Entregue (arquivo + manifesto) ou já restaurado e apagado pelo secundário (marcador, D69).</summary>
    private static async Task<bool> HasManifestAsync(string final, string sha256, CancellationToken ct)
        => (File.Exists(final) && await BackupManifest.TryReadAsync(final + BackupManifest.Extension, ct) is { } m
               && string.Equals(m.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
           || (await BackupManifest.TryReadAsync(final + BackupManifest.AppliedExtension, ct, BackupManifest.AppliedExtension) is { } applied
               && string.Equals(applied.Sha256, sha256, StringComparison.OrdinalIgnoreCase));

    public async Task ReceiveAsync(PeerShipHeader header, Stream content, Guid senderAgentId, string senderThumbprint, CancellationToken ct)
    {
        var m = header.Manifest;
        Authorize(header.GroupId, header.Generation, m.DatabaseName, m.FileName, senderAgentId, senderThumbprint);
        if (m.SizeBytes < 0 || string.IsNullOrWhiteSpace(m.Sha256)) throw new PeerRejectedException("Manifesto inválido.");

        var final = FinalPath(m.DatabaseName, m.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        if (await HasManifestAsync(final, m.Sha256, ct)) return; // já entregue: idempotente

        var partial = final + ".partial";
        try
        {
            long written;
            string sha;
            await using (var dst = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[1 << 18];
                written = 0;
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    written += read;
                    if (written > m.SizeBytes) throw new PeerRejectedException($"{m.FileName}: tamanho maior que o do manifesto.");
                    hash.AppendData(buffer, 0, read);
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
            if (written != m.SizeBytes) throw new PeerRejectedException($"{m.FileName}: chegou com tamanho {written}, esperado {m.SizeBytes}.");
            if (!string.Equals(sha, m.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new PeerRejectedException($"{m.FileName}: SHA-256 divergente; cópia descartada.");
            File.Move(partial, final, overwrite: true);
            await m.WriteAsync(final + BackupManifest.Extension, ct);
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    private string FinalPath(string database, string fileName)
        => Path.Combine(inboxRoot, SqlBackupExecutor.SafeName(database), fileName);

    private void Authorize(Guid groupId, long generation, string database, string fileName, Guid senderAgentId, string senderThumbprint)
    {
        var a = assignments().FirstOrDefault(x => x.GroupId == groupId);
        if (a is not { Role: "Secondary" }) throw new PeerRejectedException("Este servidor não é secundário do grupo.");
        if (a.AllowedSenders?.Any(s => s.AgentId == senderAgentId && string.Equals(s.Thumbprint, senderThumbprint, StringComparison.OrdinalIgnoreCase)) != true)
            throw new PeerRejectedException("Remetente não autorizado: não é o agente do primário atual.");
        if (generation != a.Generation)
            throw new PeerRejectedException($"Remetente na geração {generation}, mas o grupo está na geração {a.Generation}.");
        if (!a.Databases.Any(d => string.Equals(d, database, StringComparison.OrdinalIgnoreCase)))
            throw new PeerRejectedException($"O banco '{database}' não faz parte do grupo.");
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > MaxFileNameLength || fileName is "." or ".."
            || Path.GetFileName(fileName) != fileName || fileName.IndexOfAny(['/', '\\', ':']) >= 0
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || fileName.EndsWith(BackupManifest.Extension, StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(BackupManifest.AppliedExtension, StringComparison.OrdinalIgnoreCase))
            throw new PeerRejectedException($"Nome de arquivo inválido: '{fileName}'.");
    }
}
