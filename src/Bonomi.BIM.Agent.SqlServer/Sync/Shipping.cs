using System.Text.Json;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Agent.SqlServer.Sync;

/// <summary>Contrato do agente com o BIM para a sincronização (SDD §15.4).</summary>
public interface ISyncGateway
{
    Task<IReadOnlyList<SyncAssignment>> GetSyncAssignmentsAsync(CancellationToken ct);
    Task ReportSyncStatusAsync(SyncStatusReport report, CancellationToken ct);
}

/// <summary>
/// Manifesto gravado ao lado de cada arquivo entregue (SDD §15.2). Só é escrito depois que o arquivo chegou inteiro
/// e com o SHA-256 conferido; arquivo sem manifesto ainda está chegando.
/// </summary>
public sealed record BackupManifest(
    int Version, string DatabaseName, string BackupType, string FileName, long SizeBytes, string Sha256, Guid BackupSetUuid,
    decimal FirstLsn, decimal LastLsn, decimal DatabaseBackupLsn, Guid RecoveryForkId, DateTimeOffset StartedAt, DateTimeOffset FinishedAt,
    Guid? FirstRecoveryForkId = null)
{
    public const string Extension = ".json";
    /// <summary>Marcador do secundário (SDD §34, D69): o arquivo já foi restaurado e apagado; o conteúdo é o manifesto.</summary>
    public const string AppliedExtension = ".applied";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public bool IsFull => BackupType == "Full";

    public static async Task<BackupManifest?> TryReadAsync(string path, CancellationToken ct, string extension = Extension)
    {
        try
        {
            if (!File.Exists(path)) return null;
            await using var s = File.OpenRead(path);
            var m = await JsonSerializer.DeserializeAsync<BackupManifest>(s, Json, ct);
            return m is { Version: 1 } && m.FileName == Path.GetFileName(path)[..^extension.Length] ? m : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Gravação atômica: temporário + rename.</summary>
    public async Task WriteAsync(string path, CancellationToken ct)
    {
        var tmp = path + ".tmp";
        await using (var s = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(s, this, Json, ct);
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed record ShippableBackup(BackupManifest Manifest, string LocalPath);

/// <summary>Backups do primário que devem chegar aos secundários.</summary>
public interface IShippingSource
{
    Task<IReadOnlyList<ShippableBackup>> ListShippableAsync(string database, CancellationToken ct);
}

public sealed record ShipResult(int Shipped, string? Error);

/// <summary>Envio direto ao agente do secundário por mTLS (SDD §23); a implementação gRPC fica no host do agente.</summary>
public interface IPeerShipper
{
    Task<ShipResult> ShipAsync(ShippingTarget target, SyncAssignment assignment, string database, IReadOnlyList<ShippableBackup> backups, CancellationToken ct);
}

/// <summary>
/// Envio para a pasta de entrada de um secundário (RF085, RF086). Decide pela existência do manifesto no destino,
/// então é idempotente e retoma sozinho depois de uma queda da rede (CT006, CT007). Um arquivo rejeitado pelo
/// secundário perde o manifesto e é reenviado no ciclo seguinte.
/// </summary>
public sealed class BackupShipper
{
    public async Task<ShipResult> ShipAsync(string database, IReadOnlyList<ShippableBackup> backups, string destinationRoot, CancellationToken ct)
    {
        var shipped = 0;
        if (!Path.IsPathFullyQualified(destinationRoot))
            return new ShipResult(0, $"A pasta de entrega '{destinationRoot}' não é um caminho absoluto neste servidor.");
        try
        {
            var dir = Path.Combine(destinationRoot, SqlBackupExecutor.SafeName(database));
            Directory.CreateDirectory(dir);
            foreach (var b in backups.OrderBy(b => b.Manifest.FinishedAt))
            {
                var final = Path.Combine(dir, b.Manifest.FileName);
                var manifestPath = final + BackupManifest.Extension;
                if (File.Exists(manifestPath) || File.Exists(final + BackupManifest.AppliedExtension)) continue;

                if (!File.Exists(final) || !string.Equals(await BackupHasher.ComputeSha256Async(final, ct), b.Manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    var partial = final + ".partial";
                    await using (var src = new FileStream(b.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                    await using (var dst = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                        await src.CopyToAsync(dst, ct);
                    if (!string.Equals(await BackupHasher.ComputeSha256Async(partial, ct), b.Manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(partial);
                        return new ShipResult(shipped, $"SHA-256 divergente ao enviar {b.Manifest.FileName}; cópia descartada.");
                    }
                    File.Move(partial, final, overwrite: true);
                }
                await b.Manifest.WriteAsync(manifestPath, ct);
                shipped++;
            }
            return new ShipResult(shipped, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ShipResult(shipped, $"Destino indisponível: {ex.Message}");
        }
    }
}
