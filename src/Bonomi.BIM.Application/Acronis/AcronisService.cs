using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Monitoring;
using Bonomi.BIM.Contracts.Acronis;
using Bonomi.BIM.Domain.Acronis;
using Bonomi.BIM.Domain.Alerts;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.Application.Acronis;

public interface IAcronisRepository
{
    Task<IReadOnlyList<AcronisIntegration>> ListIntegrationsAsync(CancellationToken ct);
    Task AddIntegrationAsync(AcronisIntegration integration, CancellationToken ct);
    Task RemoveIntegrationAsync(AcronisIntegration integration, CancellationToken ct);
    Task<IReadOnlyList<AcronisWorkload>> ListWorkloadsAsync(CancellationToken ct);
    Task AddWorkloadAsync(AcronisWorkload workload, CancellationToken ct);
    Task RemoveWorkloadAsync(AcronisWorkload workload, CancellationToken ct);
    Task SaveChangesAsync(CancellationToken ct);
}

/// <summary>Credencial em claro, só em memória durante a chamada.</summary>
public sealed record AcronisConnection(string DatacenterUrl, string ClientId, string ClientSecret, string? TenantId);

/// <summary>Leitura do estado da proteção na API do Acronis (SDD §28.2). Lança em caso de falha, sem expor o segredo.</summary>
public interface IAcronisClient
{
    Task<IReadOnlyList<AcronisResourceStatus>> ListStatusesAsync(AcronisConnection connection, CancellationToken ct);
}

/// <summary>Monitoramento do Acronis Cyber Protect Cloud (RF071 revisto, SDD §28, §32). Somente leitura (D42), várias contas (D61).</summary>
public sealed class AcronisService(IAcronisRepository repo, IAcronisClient client, IServerRepository servers, ISecretProtector secrets,
    IAuditLog audit, IClock clock, int syncMinutes = 10)
{
    // ---- Rotas antigas: agem sobre a conta original (D63) ----

    public async Task<AcronisIntegrationDto> GetAsync(CancellationToken ct)
    {
        var i = await DefaultAsync(ct);
        var workloads = await repo.ListWorkloadsAsync(ct);
        var machines = workloads.Count(w => !w.Removed && (i is null || w.IntegrationId == i.Id));
        return i is null
            ? new AcronisIntegrationDto(false, false, null, null, null, false, null, null, null, machines, syncMinutes)
            : new AcronisIntegrationDto(true, i.Enabled, i.DatacenterUrl, i.ClientId, i.TenantId, i.ProtectedSecret is not null,
                i.LastSyncAt, i.LastAttemptAt, i.LastError, machines, syncMinutes);
    }

    public async Task<AcronisIntegrationDto> SaveAsync(SaveAcronisIntegrationRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var secret = string.IsNullOrEmpty(req.ClientSecret) ? null : secrets.Protect(req.ClientSecret);
        var i = await DefaultAsync(ct);
        if (i is null)
        {
            if ((await repo.ListIntegrationsAsync(ct)).Any(x => SameName(x.Name, AcronisIntegration.DefaultName)))
                throw new ConflictException($"Já existe uma conta chamada \"{AcronisIntegration.DefaultName}\".");
            i = AcronisIntegration.Create(req.DatacenterUrl, req.ClientId, req.TenantId, secret, req.Enabled, now);
            await repo.AddIntegrationAsync(i, ct);
        }
        else i.Update(req.DatacenterUrl, req.ClientId, req.TenantId, secret, req.Enabled, now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "acronis.integration.update", "integration/acronis", "Success",
            $"ativo={i.Enabled} url={i.DatacenterUrl} client={i.ClientId} tenant={i.TenantId ?? "-"} segredo={(secret is null ? "mantido" : "alterado")}", now), ct);
        await repo.SaveChangesAsync(ct);
        return await GetAsync(ct);
    }

    /// <summary>Testa a credencial lendo as máquinas, sem gravar nada além da auditoria.</summary>
    public async Task<AcronisSyncResult> TestAsync(Actor actor, CancellationToken ct)
        => await TestAccountAsync((await DefaultAsync(ct) ?? throw new ConflictException("Configure a integração com o Acronis antes de testar.")).Id, actor, ct);

    public async Task<AcronisSyncResult> SyncAsync(CancellationToken ct)
        => await SyncAccountAsync((await DefaultAsync(ct) ?? throw new ConflictException("Configure a integração com o Acronis antes de sincronizar.")).Id, ct);

    /// <summary>Sincroniza as contas vencidas; devolve o resultado da última (compatível com o laço antigo).</summary>
    public async Task<AcronisSyncResult?> SyncIfDueAsync(TimeSpan interval, CancellationToken ct)
        => (await SyncDueAccountsAsync(interval, ct)).LastOrDefault();

    // ---- Contas (D61–D64) ----

    public async Task<IReadOnlyList<AcronisAccountDto>> ListAccountsAsync(CancellationToken ct)
    {
        var workloads = await repo.ListWorkloadsAsync(ct);
        return (await repo.ListIntegrationsAsync(ct)).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(i => ToDto(i, workloads.Count(w => !w.Removed && w.IntegrationId == i.Id))).ToList();
    }

    public async Task<AcronisAccountDto> CreateAccountAsync(SaveAcronisAccountRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        await EnsureUniqueNameAsync(req.Name, null, ct);
        var secret = string.IsNullOrEmpty(req.ClientSecret) ? null : secrets.Protect(req.ClientSecret);
        var i = AcronisIntegration.CreateAccount(req.Name, req.DatacenterUrl, req.ClientId, req.TenantId, secret, req.Enabled, now);
        await repo.AddIntegrationAsync(i, ct);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "acronis.account.create", Target(i), "Success", Describe(i, secret), now), ct);
        await repo.SaveChangesAsync(ct);
        return ToDto(i, 0);
    }

    public async Task<AcronisAccountDto> UpdateAccountAsync(Guid id, SaveAcronisAccountRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var i = await FindAsync(id, ct);
        await EnsureUniqueNameAsync(req.Name, id, ct);
        var secret = string.IsNullOrEmpty(req.ClientSecret) ? null : secrets.Protect(req.ClientSecret);
        i.Rename(req.Name);
        i.Update(req.DatacenterUrl, req.ClientId, req.TenantId, secret, req.Enabled, now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "acronis.account.update", Target(i), "Success", Describe(i, secret), now), ct);
        await repo.SaveChangesAsync(ct);
        return (await ListAccountsAsync(ct)).Single(a => a.Id == id);
    }

    /// <summary>Apaga a conta e as máquinas dela (D62). Não mexe em nada no Acronis.</summary>
    public async Task DeleteAccountAsync(Guid id, Actor actor, CancellationToken ct)
    {
        var i = await FindAsync(id, ct);
        var mine = (await repo.ListWorkloadsAsync(ct)).Where(w => w.IntegrationId == id).ToList();
        foreach (var w in mine) await repo.RemoveWorkloadAsync(w, ct);
        await repo.RemoveIntegrationAsync(i, ct);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "acronis.account.delete", Target(i), "Success",
            $"conta={i.Name} {mine.Count} máquina(s) removida(s) do BIM", clock.UtcNow), ct);
        await repo.SaveChangesAsync(ct);
    }

    public async Task<AcronisSyncResult> TestAccountAsync(Guid id, Actor actor, CancellationToken ct)
    {
        var i = await FindAsync(id, ct);
        AcronisSyncResult result;
        try { result = new AcronisSyncResult(true, (await client.ListStatusesAsync(Connection(i), ct)).Count, 0, 0, null); }
        catch (Exception ex) when (ex is not OperationCanceledException) { result = new AcronisSyncResult(false, 0, 0, 0, ex.Message); }
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, "acronis.test", Target(i), result.Ok ? "Success" : "Failed",
            result.Ok ? $"{i.Name}: {result.Machines} máquina(s)" : $"{i.Name}: {result.Error}", clock.UtcNow), ct);
        return result;
    }

    /// <summary>Sincroniza cada conta ativa cuja última tentativa passou do intervalo (D64).</summary>
    public async Task<IReadOnlyList<AcronisSyncResult>> SyncDueAccountsAsync(TimeSpan interval, CancellationToken ct)
    {
        var results = new List<AcronisSyncResult>();
        foreach (var i in (await repo.ListIntegrationsAsync(ct)).Where(i => i.Enabled).ToList())
        {
            if (i.LastAttemptAt is { } last && clock.UtcNow - last < interval) continue;
            results.Add(await SyncAccountAsync(i.Id, ct));
        }
        return results;
    }

    public async Task<AcronisSyncResult> SyncAccountAsync(Guid id, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var i = await FindAsync(id, ct);
        IReadOnlyList<AcronisResourceStatus> machines;
        try { machines = await client.ListStatusesAsync(Connection(i), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            i.RecordSync(false, ex.Message, now);
            await repo.SaveChangesAsync(ct);
            return new AcronisSyncResult(false, 0, 0, 0, ex.Message);
        }

        var serverList = (await servers.ListAsync(null, 0, 10_000, ct)).Select(s => (s.Id, s.Name, s.Hostname)).ToList();
        var existing = (await repo.ListWorkloadsAsync(ct)).Where(w => w.IntegrationId == i.Id).ToDictionary(w => w.ExternalId);
        int added = 0, removed = 0;
        foreach (var m in machines.GroupBy(m => m.Id).Select(g => g.First()))
        {
            var serverId = AcronisMatcher.Match(m.Name, serverList);
            if (existing.Remove(m.Id, out var w)) w.Update(m, serverId, now);
            else { await repo.AddWorkloadAsync(AcronisWorkload.Create(m, serverId, now, i.Id), ct); added++; }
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
        var accounts = (await repo.ListIntegrationsAsync(ct)).ToDictionary(i => i.Id, i => i.Name);
        return (await repo.ListWorkloadsAsync(ct)).OrderBy(w => w.Removed).ThenByDescending(w => w.StatusLevel).ThenBy(w => w.Name)
            .Select(w => new AcronisWorkloadDto(w.Id, w.ExternalId, w.Name, w.Status, w.StatusLevel, w.Plans, w.HasBackupPlan, w.LastBackupRun,
                w.LastBackupSuccess, w.NextBackupRun, w.HoursSinceSuccess(now), w.ServerId,
                w.ServerId is { } sid ? names.GetValueOrDefault(sid) : null, w.Removed, w.UpdatedAt,
                w.IntegrationId, accounts.GetValueOrDefault(w.IntegrationId))).ToList();
    }

    /// <summary>Leituras para o motor de alertas (D45–D47, D64). Conta desativada não gera nada.</summary>
    public static async Task<List<AlertObservation>> ObserveAsync(IAcronisRepository repo, IReadOnlyList<Server> serverList, DateTimeOffset now, CancellationToken ct)
    {
        var list = new List<AlertObservation>();
        var accounts = (await repo.ListIntegrationsAsync(ct)).Where(i => i.Enabled).ToList();
        if (accounts.Count == 0) return list;
        var several = (await repo.ListIntegrationsAsync(ct)).Count > 1;
        var workloads = await repo.ListWorkloadsAsync(ct);

        foreach (var i in accounts)
        {
            var label = i.Id == AcronisIntegration.SingletonId && i.Name == AcronisIntegration.DefaultName ? "Acronis" : $"Acronis {i.Name}";
            var prefix = several ? label : "Acronis";
            var minutes = Math.Max(0, (now - (i.LastSyncAt ?? i.UpdatedAt)).TotalMinutes);
            list.Add(new(new(AlertRule.Keys.AcronisSync, Target(i)), Target(i), label, minutes,
                i.LastError is { } err ? $"{label} sem sincronizar há {minutes:0} min: {err}" : $"{label} sincronizado há {minutes:0} min", Window: [minutes]));

            foreach (var w in workloads.Where(w => w.IntegrationId == i.Id))
            {
                if (w.Removed || !w.HasBackupPlan) continue;
                var server = w.ServerId is { } sid ? serverList.FirstOrDefault(s => s.Id == sid) : null;
                var root = server is null ? $"acronis/{w.Id}" : $"server/{server.Id}";
                var rootName = server?.Name ?? w.Name;
                var maintenance = server?.InMaintenance ?? false;
                var hours = w.HoursSinceSuccess(now)!.Value;
                list.Add(new(new(AlertRule.Keys.AcronisBackupAge, $"acronis/{w.Id}"), root, rootName, hours,
                    w.LastBackupSuccess is null ? $"{prefix}: {w.Name} sem backup com sucesso desde que o BIM a viu ({hours:0} h)"
                        : $"{prefix}: último backup de {w.Name} com sucesso há {hours:0} h", Window: [hours], Suppressed: maintenance));
                list.Add(new(new(AlertRule.Keys.AcronisStatus, $"acronis/{w.Id}/status"), root, rootName, w.StatusLevel,
                    $"{prefix}: proteção de {w.Name} em estado \"{w.Status}\"", Window: [w.StatusLevel], Suppressed: maintenance));
            }
        }
        return list;
    }

    private static string Target(AcronisIntegration i) => i.Id == AcronisIntegration.SingletonId ? "integration/acronis" : $"integration/acronis/{i.Id}";

    private static string Describe(AcronisIntegration i, string? newSecret)
        => $"conta={i.Name} ativo={i.Enabled} url={i.DatacenterUrl} client={i.ClientId} tenant={i.TenantId ?? "-"} segredo={(newSecret is null ? "mantido" : "alterado")}";

    private static bool SameName(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task EnsureUniqueNameAsync(string name, Guid? self, CancellationToken ct)
    {
        if ((await repo.ListIntegrationsAsync(ct)).Any(i => i.Id != self && SameName(i.Name, name ?? "")))
            throw new ConflictException($"Já existe uma conta do Acronis chamada \"{(name ?? "").Trim()}\".");
    }

    private async Task<AcronisIntegration?> DefaultAsync(CancellationToken ct)
        => (await repo.ListIntegrationsAsync(ct)).FirstOrDefault(i => i.Id == AcronisIntegration.SingletonId);

    private async Task<AcronisIntegration> FindAsync(Guid id, CancellationToken ct)
        => (await repo.ListIntegrationsAsync(ct)).FirstOrDefault(i => i.Id == id) ?? throw new NotFoundException("Conta do Acronis não encontrada.");

    private AcronisAccountDto ToDto(AcronisIntegration i, int machines) => new(i.Id, i.Name, i.Enabled, i.DatacenterUrl, i.ClientId, i.TenantId,
        i.ProtectedSecret is not null, i.LastSyncAt, i.LastAttemptAt, i.LastError, machines, syncMinutes);

    private AcronisConnection Connection(AcronisIntegration i)
        => new(i.DatacenterUrl, i.ClientId, secrets.Unprotect(i.ProtectedSecret!), i.TenantId);
}
