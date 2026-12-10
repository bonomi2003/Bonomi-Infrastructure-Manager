using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Monitoring;
using Bonomi.BIM.Contracts.Acronis;
using Bonomi.BIM.Domain.Acronis;
using Bonomi.BIM.Domain.Alerts;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.Application.Acronis;

public interface IAcronisRepository
{
    Task<AcronisIntegration?> GetIntegrationAsync(CancellationToken ct);
    Task AddIntegrationAsync(AcronisIntegration integration, CancellationToken ct);
    Task<IReadOnlyList<AcronisWorkload>> ListWorkloadsAsync(CancellationToken ct);
    Task AddWorkloadAsync(AcronisWorkload workload, CancellationToken ct);
    Task SaveChangesAsync(CancellationToken ct);
}

/// <summary>Credencial em claro, só em memória durante a chamada.</summary>
public sealed record AcronisConnection(string DatacenterUrl, string ClientId, string ClientSecret, string? TenantId);

/// <summary>Leitura do estado da proteção na API do Acronis (SDD §28.2). Lança em caso de falha, sem expor o segredo.</summary>
public interface IAcronisClient
{
    Task<IReadOnlyList<AcronisResourceStatus>> ListStatusesAsync(AcronisConnection connection, CancellationToken ct);
}

/// <summary>Monitoramento do Acronis Cyber Protect Cloud (RF071 revisto, SDD §28). Somente leitura (D42).</summary>
public sealed class AcronisService(IAcronisRepository repo, IAcronisClient client, IServerRepository servers, ISecretProtector secrets,
    IAuditLog audit, IClock clock, int syncMinutes = 10)
{
    public async Task<AcronisIntegrationDto> GetAsync(CancellationToken ct)
    {
        var i = await repo.GetIntegrationAsync(ct);
        var machines = (await repo.ListWorkloadsAsync(ct)).Count(w => !w.Removed);
        return i is null
            ? new AcronisIntegrationDto(false, false, null, null, null, false, null, null, null, machines, syncMinutes)
            : new AcronisIntegrationDto(true, i.Enabled, i.DatacenterUrl, i.ClientId, i.TenantId, i.ProtectedSecret is not null,
                i.LastSyncAt, i.LastAttemptAt, i.LastError, machines, syncMinutes);
    }

    public async Task<AcronisIntegrationDto> SaveAsync(SaveAcronisIntegrationRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var secret = string.IsNullOrEmpty(req.ClientSecret) ? null : secrets.Protect(req.ClientSecret);
        var i = await repo.GetIntegrationAsync(ct);
        if (i is null) await repo.AddIntegrationAsync(AcronisIntegration.Create(req.DatacenterUrl, req.ClientId, req.TenantId, secret, req.Enabled, now), ct);
        else i.Update(req.DatacenterUrl, req.ClientId, req.TenantId, secret, req.Enabled, now);
        i = (await repo.GetIntegrationAsync(ct))!;
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "acronis.integration.update", "integration/acronis", "Success",
            $"ativo={i.Enabled} url={i.DatacenterUrl} client={i.ClientId} tenant={i.TenantId ?? "-"} segredo={(secret is null ? "mantido" : "alterado")}", now), ct);
        await repo.SaveChangesAsync(ct);
        return await GetAsync(ct);
    }

    /// <summary>Testa a credencial lendo as máquinas, sem gravar nada além da auditoria.</summary>
    public async Task<AcronisSyncResult> TestAsync(Actor actor, CancellationToken ct)
    {
        var i = await repo.GetIntegrationAsync(ct) ?? throw new ConflictException("Configure a integração com o Acronis antes de testar.");
        AcronisSyncResult result;
        try { result = new AcronisSyncResult(true, (await client.ListStatusesAsync(Connection(i), ct)).Count, 0, 0, null); }
        catch (Exception ex) when (ex is not OperationCanceledException) { result = new AcronisSyncResult(false, 0, 0, 0, ex.Message); }
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "acronis.test", "integration/acronis", result.Ok ? "Success" : "Failed",
            result.Ok ? $"{result.Machines} máquina(s)" : result.Error, clock.UtcNow), ct);
        return result;
    }

    /// <summary>Sincroniza se a integração está ativa e a última tentativa passou do intervalo (D44).</summary>
    public async Task<AcronisSyncResult?> SyncIfDueAsync(TimeSpan interval, CancellationToken ct)
    {
        var i = await repo.GetIntegrationAsync(ct);
        if (i is null || !i.Enabled) return null;
        if (i.LastAttemptAt is { } last && clock.UtcNow - last < interval) return null;
        return await SyncAsync(ct);
    }

    public async Task<AcronisSyncResult> SyncAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var i = await repo.GetIntegrationAsync(ct) ?? throw new ConflictException("Configure a integração com o Acronis antes de sincronizar.");
        IReadOnlyList<AcronisResourceStatus> machines;
        try { machines = await client.ListStatusesAsync(Connection(i), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            i.RecordSync(false, ex.Message, now);
            await repo.SaveChangesAsync(ct);
            return new AcronisSyncResult(false, 0, 0, 0, ex.Message);
        }

        var serverList = (await servers.ListAsync(null, 0, 10_000, ct)).Select(s => (s.Id, s.Name, s.Hostname)).ToList();
        var existing = (await repo.ListWorkloadsAsync(ct)).ToDictionary(w => w.ExternalId);
        int added = 0, removed = 0;
        foreach (var m in machines.GroupBy(m => m.Id).Select(g => g.First()))
        {
            var serverId = AcronisMatcher.Match(m.Name, serverList);
            if (existing.Remove(m.Id, out var w)) w.Update(m, serverId, now);
            else { await repo.AddWorkloadAsync(AcronisWorkload.Create(m, serverId, now), ct); added++; }
        }
        foreach (var gone in existing.Values.Where(w => !w.Removed)) { gone.MarkRemoved(now); removed++; }
        i.RecordSync(true, null, now);
        await repo.SaveChangesAsync(ct);
        return new AcronisSyncResult(true, machines.Count, added, removed, null);
    }

    public async Task<IReadOnlyList<AcronisWorkloadDto>> ListWorkloadsAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var names = (await servers.ListAsync(null, 0, 10_000, ct)).ToDictionary(s => s.Id, s => s.Name);
        return (await repo.ListWorkloadsAsync(ct)).OrderBy(w => w.Removed).ThenByDescending(w => w.StatusLevel).ThenBy(w => w.Name)
            .Select(w => new AcronisWorkloadDto(w.Id, w.ExternalId, w.Name, w.Status, w.StatusLevel, w.Plans, w.HasBackupPlan, w.LastBackupRun,
                w.LastBackupSuccess, w.NextBackupRun, w.HoursSinceSuccess(now), w.ServerId,
                w.ServerId is { } sid ? names.GetValueOrDefault(sid) : null, w.Removed, w.UpdatedAt)).ToList();
    }

    /// <summary>Leituras para o motor de alertas (D45–D47). Integração desativada não gera nada.</summary>
    public static async Task<List<AlertObservation>> ObserveAsync(IAcronisRepository repo, IReadOnlyList<Server> serverList, DateTimeOffset now, CancellationToken ct)
    {
        var list = new List<AlertObservation>();
        var i = await repo.GetIntegrationAsync(ct);
        if (i is null || !i.Enabled) return list;

        var minutes = Math.Max(0, (now - (i.LastSyncAt ?? i.UpdatedAt)).TotalMinutes);
        list.Add(new(new(AlertRule.Keys.AcronisSync, "integration/acronis"), "integration/acronis", "Acronis", minutes,
            i.LastError is { } err ? $"Acronis sem sincronizar há {minutes:0} min: {err}" : $"Acronis sincronizado há {minutes:0} min", Window: [minutes]));

        foreach (var w in await repo.ListWorkloadsAsync(ct))
        {
            if (w.Removed || !w.HasBackupPlan) continue;
            var server = w.ServerId is { } sid ? serverList.FirstOrDefault(s => s.Id == sid) : null;
            var root = server is null ? $"acronis/{w.Id}" : $"server/{server.Id}";
            var rootName = server?.Name ?? w.Name;
            var maintenance = server?.InMaintenance ?? false;
            var hours = w.HoursSinceSuccess(now)!.Value;
            list.Add(new(new(AlertRule.Keys.AcronisBackupAge, $"acronis/{w.Id}"), root, rootName, hours,
                w.LastBackupSuccess is null ? $"Acronis: {w.Name} sem backup com sucesso desde que o BIM a viu ({hours:0} h)"
                    : $"Acronis: último backup de {w.Name} com sucesso há {hours:0} h", Window: [hours], Suppressed: maintenance));
            list.Add(new(new(AlertRule.Keys.AcronisStatus, $"acronis/{w.Id}/status"), root, rootName, w.StatusLevel,
                $"Acronis: proteção de {w.Name} em estado \"{w.Status}\"", Window: [w.StatusLevel], Suppressed: maintenance));
        }
        return list;
    }

    private AcronisConnection Connection(AcronisIntegration i)
        => new(i.DatacenterUrl, i.ClientId, secrets.Unprotect(i.ProtectedSecret!), i.TenantId);
}
