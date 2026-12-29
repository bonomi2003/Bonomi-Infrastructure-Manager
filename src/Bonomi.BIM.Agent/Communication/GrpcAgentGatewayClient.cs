using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Grpc;
using Grpc.Net.Client;

namespace Bonomi.BIM.Agent.Communication;

/// <summary>Transporte de heartbeat do agente.</summary>
public interface IHeartbeatTransport
{
    Task SendAsync(HeartbeatRequest request, CancellationToken ct);
}

/// <summary>Operações do canal mTLS além do heartbeat: inventário Docker e comandos (SDD §13).</summary>
public interface IAgentGateway
{
    Task<int> ReportInventoryAsync(IReadOnlyList<ContainerReport> containers, CancellationToken ct);
    Task<IReadOnlyList<AgentCommandEnvelope>> PullCommandsAsync(int max, CancellationToken ct);
    Task ReportCommandResultAsync(AgentCommandResult result, CancellationToken ct);
}

/// <summary>Heartbeat via REST com credencial bearer (agentes registrados sem certificado).</summary>
public sealed class RestHeartbeatTransport(IBimClient client, AgentIdentity identity) : IHeartbeatTransport
{
    public Task SendAsync(HeartbeatRequest request, CancellationToken ct) => client.SendHeartbeatAsync(identity, request, ct);
}

/// <summary>Cliente do AgentGateway: HTTP/2 + TLS com certificado de cliente e CA do servidor fixada (SDD §12.5).</summary>
public sealed class GrpcAgentGatewayClient : IHeartbeatTransport, IAgentGateway, Bonomi.BIM.Agent.SqlServer.ISqlGateway,
    Bonomi.BIM.Agent.SqlServer.Sync.ISyncGateway, Bonomi.BIM.Agent.SqlServer.Sync.ISqlRouteGateway, IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly AgentGateway.AgentGatewayClient _client;
    private readonly X509Certificate2 _clientCertificate;
    private readonly X509Certificate2 _ca;

    public GrpcAgentGatewayClient(string gatewayUrl, AgentCertificateStore store)
    {
        _clientCertificate = store.LoadClientCertificate();
        _ca = store.LoadCaCertificate();
        var handler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true };
        handler.SslOptions.ClientCertificates = new X509CertificateCollection { _clientCertificate };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
            (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0
            && (errors & SslPolicyErrors.RemoteCertificateNotAvailable) == 0
            && cert is X509Certificate2 server
            && AgentCertificateStore.IsIssuedBy(server, _ca);
        _channel = GrpcChannel.ForAddress(gatewayUrl, new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
        _client = new AgentGateway.AgentGatewayClient(_channel);
    }

    public async Task SendAsync(HeartbeatRequest request, CancellationToken ct)
        => LastPendingCommands = (await _client.HeartbeatAsync(request.ToMessage(), deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: ct)).PendingCommands;

    /// <summary>Último heartbeat: quantos comandos aguardam este agente.</summary>
    public int LastPendingCommands { get; private set; }

    public async Task<int> ReportInventoryAsync(IReadOnlyList<ContainerReport> containers, CancellationToken ct)
    {
        var msg = new ContainerInventory();
        msg.Containers.AddRange(containers.Select(c => c.ToMessage()));
        return (await _client.ReportInventoryAsync(msg, deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: ct)).Containers;
    }

    public async Task<IReadOnlyList<AgentCommandEnvelope>> PullCommandsAsync(int max, CancellationToken ct)
        => (await _client.PullCommandsAsync(new PullCommandsRequest { Max = max }, deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: ct))
            .Commands.Select(c => c.ToEnvelope()).ToList();

    public async Task ReportCommandResultAsync(AgentCommandResult result, CancellationToken ct)
        => await _client.ReportCommandResultAsync(result.ToMessage(), deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: ct);

    public async Task ReportDatabasesAsync(IReadOnlyList<DatabaseReport> databases, CancellationToken ct)
    {
        var msg = new DatabaseInventory();
        msg.Databases.AddRange(databases.Select(d => d.ToMessage()));
        await _client.ReportDatabasesAsync(msg, deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: ct);
    }

    public async Task ReportBackupAsync(BackupReport backup, CancellationToken ct)
        => await _client.ReportBackupAsync(backup.ToMessage(), deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: ct);

    public async Task<IReadOnlyList<Bonomi.BIM.Contracts.Sync.SyncAssignment>> GetSyncAssignmentsAsync(CancellationToken ct)
        => (await _client.GetSyncAssignmentsAsync(new SyncAssignmentsRequest(), deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct))
            .Assignments.Select(a => a.ToAssignment()).ToList();

    public async Task<IReadOnlyList<Bonomi.BIM.Contracts.Databases.AgentBackupPolicy>?> GetBackupPoliciesAsync(CancellationToken ct)
    {
        try
        {
            return (await _client.GetBackupPoliciesAsync(new BackupPoliciesRequest(), deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct))
                .Policies.Select(p => p.ToPolicy()).ToList();
        }
        catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.Unimplemented) { return null; } // BIM antigo
    }

    public async Task<IReadOnlyList<Bonomi.BIM.Contracts.Sync.SqlRoute>?> SyncSqlRoutesAsync(
        IReadOnlyList<Bonomi.BIM.Contracts.Sync.SqlRouteStatus> statuses, CancellationToken ct)
    {
        var request = new SqlRoutesRequest();
        request.Statuses.AddRange(statuses.Select(s => s.ToMessage()));
        try
        {
            return (await _client.SyncSqlRoutesAsync(request, deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: ct)).Routes.Select(r => r.ToRoute()).ToList();
        }
        catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.Unimplemented) { return null; } // BIM antigo
    }

    public async Task ReportSyncStatusAsync(Bonomi.BIM.Contracts.Sync.SyncStatusReport report, CancellationToken ct)
        => await _client.ReportSyncStatusAsync(report.ToMessage(), deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: ct);

    /// <summary>Gera nova chave/CSR, pede a renovação autenticado pelo certificado atual e grava o novo certificado.</summary>
    public async Task RenewCertificateAsync(AgentCertificateStore store, CancellationToken ct)
    {
        var csr = store.CreatePendingCsr(Environment.MachineName);
        var resp = await _client.RenewCertificateAsync(new RenewCertificateRequest { CsrPem = csr }, cancellationToken: ct);
        store.CompletePending(resp.CertificatePem, _ca.ExportCertificatePem());
    }

    public void Dispose()
    {
        _channel.Dispose();
        _clientCertificate.Dispose();
        _ca.Dispose();
    }
}
