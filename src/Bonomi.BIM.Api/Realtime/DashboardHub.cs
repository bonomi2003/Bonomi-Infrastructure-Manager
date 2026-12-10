using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Contracts.Docker;
using Bonomi.BIM.Contracts.Servers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Bonomi.BIM.Api.Realtime;

/// <summary>Hub do dashboard (RF010, SDD §13.5). Só envia do servidor para o cliente.</summary>
[Authorize(Policy = Permissions.ServersRead)]
public sealed class DashboardHub : Hub
{
    public const string Path = "/hubs/dashboard";
}

/// <summary>Publica eventos no hub. Falha de entrega é registrada e não interrompe o caso de uso.</summary>
internal sealed class SignalRRealtimeNotifier(IHubContext<DashboardHub> hub, ILogger<SignalRRealtimeNotifier> logger) : IRealtimeNotifier
{
    public Task ServerChangedAsync(ServerDto server, CancellationToken ct) => Send("serverChanged", server, ct);
    public Task ContainersChangedAsync(Guid serverId, CancellationToken ct) => Send("containersChanged", serverId, ct);
    public Task OperationChangedAsync(OperationDto operation, CancellationToken ct) => Send("operationChanged", operation, ct);
    public Task DatabasesChangedAsync(Guid serverId, CancellationToken ct) => Send("databasesChanged", serverId, ct);
    public Task BackupRecordedAsync(Bonomi.BIM.Contracts.Databases.BackupDto backup, CancellationToken ct) => Send("backupRecorded", backup, ct);
    public Task SyncChangedAsync(Guid groupId, CancellationToken ct) => Send("syncChanged", groupId, ct);
    public Task FailoverChangedAsync(Guid failoverId, CancellationToken ct) => Send("failoverChanged", failoverId, ct);
    public Task ApplicationChangedAsync(Guid applicationId, CancellationToken ct) => Send("applicationChanged", applicationId, ct);
    public Task IncidentChangedAsync(Guid incidentId, CancellationToken ct) => Send("incidentChanged", incidentId, ct);

    private async Task Send(string method, object payload, CancellationToken ct)
    {
        try { await hub.Clients.All.SendAsync(method, payload, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Falha ao publicar {Method} no hub do dashboard.", method);
        }
    }
}
