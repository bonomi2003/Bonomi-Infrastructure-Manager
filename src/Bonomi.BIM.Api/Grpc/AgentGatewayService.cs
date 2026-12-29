using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Databases;
using Bonomi.BIM.Application.Docker;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Application.Sync;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Grpc;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Infrastructure.Security;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;

namespace Bonomi.BIM.Api.Grpc;

/// <summary>Identidade do agente extraída do certificado de cliente (CN = agentId, thumbprint SHA-256).</summary>
public static class AgentCertificateIdentity
{
    public static (Guid AgentId, string Thumbprint)? Resolve(X509Certificate2? cert, AgentCertificateAuthority ca, DateTimeOffset now)
    {
        if (cert is null || !ca.ValidateClientCertificate(cert, now)) return null;
        var cn = cert.GetNameInfo(X509NameType.SimpleName, false);
        return Guid.TryParse(cn, out var id) ? (id, cert.GetCertHashString(HashAlgorithmName.SHA256)) : null;
    }
}

/// <summary>AgentGateway gRPC (SDD §12.5). Só é exposto na porta mTLS dedicada.</summary>
public sealed class AgentGatewayService(ServerService servers, DockerService docker, DatabaseService databases, SyncService sync, SqlRoutingService routing, AgentCertificateAuthority ca, IClock clock)
    : AgentGateway.AgentGatewayBase
{
    public override async Task<InventoryAck> ReportDatabases(DatabaseInventory request, ServerCallContext context)
    {
        var (agentId, thumbprint) = Authenticate(context);
        await Guard(async () =>
        {
            await databases.ReportDatabasesAsync(agentId, thumbprint, request.Databases.Select(d => d.ToReport()).ToList(), context.CancellationToken);
            return true;
        });
        return new InventoryAck { Containers = request.Databases.Count };
    }

    public override async Task<BackupAck> ReportBackup(BackupMessage request, ServerCallContext context)
    {
        var (agentId, thumbprint) = Authenticate(context);
        var id = await Guard(() => databases.ReportBackupAsync(agentId, thumbprint, request.ToReport(), context.CancellationToken));
        return new BackupAck { BackupId = id == Guid.Empty ? "" : id.ToString() };
    }

    public override async Task<SqlRoutesResponse> SyncSqlRoutes(SqlRoutesRequest request, ServerCallContext context)
    {
        var (agentId, thumbprint) = Authenticate(context);
        var routes = await Guard(() => routing.SyncAsync(agentId, thumbprint, request.Statuses.Select(s => s.ToStatus()).ToList(), context.CancellationToken));
        var response = new SqlRoutesResponse();
        response.Routes.AddRange(routes.Select(r => r.ToMessage()));
        return response;
    }

    public override async Task<SyncAssignmentsResponse> GetSyncAssignments(SyncAssignmentsRequest request, ServerCallContext context)
    {
        var (agentId, thumbprint) = Authenticate(context);
        var list = await Guard(() => sync.GetAssignmentsAsync(agentId, thumbprint, context.CancellationToken));
        var response = new SyncAssignmentsResponse();
        response.Assignments.AddRange(list.Select(a => a.ToMessage()));
        return response;
    }

    public override async Task<BackupPoliciesResponse> GetBackupPolicies(BackupPoliciesRequest request, ServerCallContext context)
    {
        var (agentId, thumbprint) = Authenticate(context);
        var list = await Guard(() => databases.GetAgentBackupPoliciesAsync(agentId, thumbprint, context.CancellationToken));
        var response = new BackupPoliciesResponse();
        response.Policies.AddRange(list.Select(p => p.ToMessage()));
        return response;
    }

    public override async Task<SyncStatusAck> ReportSyncStatus(SyncStatusMessage request, ServerCallContext context)
    {
        var (agentId, thumbprint) = Authenticate(context);
        await Guard(async () => { await sync.ReportStatusAsync(agentId, thumbprint, request.ToReport(), context.CancellationToken); return 0; });
        return new SyncStatusAck();
    }

    public override async Task<InventoryAck> ReportInventory(ContainerInventory request, ServerCallContext context)
    {
        var (agentId, thumbprint) = Authenticate(context);
        var count = await Guard(() => docker.ReportInventoryAsync(agentId, thumbprint,
            request.Containers.Select(c => c.ToReport()).ToList(), context.CancellationToken));
        return new InventoryAck { Containers = count };
    }

    public override async Task<PullCommandsResponse> PullCommands(PullCommandsRequest request, ServerCallContext context)
    {
        var (agentId, thumbprint) = Authenticate(context);
        var commands = await Guard(() => docker.PullCommandsAsync(agentId, thumbprint, request.Max <= 0 ? 10 : request.Max, context.CancellationToken));
        var resp = new PullCommandsResponse();
        resp.Commands.AddRange(commands.Select(c => c.ToMessage()));
        return resp;
    }

    public override async Task<CommandResultAck> ReportCommandResult(CommandResult request, ServerCallContext context)
    {
        var (agentId, thumbprint) = Authenticate(context);
        await Guard(async () =>
        {
            await docker.ReportCommandResultAsync(agentId, thumbprint, request.ToResult(), context.CancellationToken);
            return true;
        });
        return new CommandResultAck();
    }

    public override async Task<HeartbeatAck> Heartbeat(HeartbeatMessage request, ServerCallContext context)
    {
        var (agentId, thumbprint) = Authenticate(context);
        var r = await Guard(() => servers.RecordHeartbeatByCertificateAsync(agentId, thumbprint, request.ToRequest(), context.CancellationToken));
        return new HeartbeatAck { ReceivedAt = Timestamp.FromDateTimeOffset(r.ReceivedAt), PendingCommands = r.PendingCommands };
    }

    public override async Task<RenewCertificateResponse> RenewCertificate(RenewCertificateRequest request, ServerCallContext context)
    {
        var (agentId, thumbprint) = Authenticate(context);
        var issued = await Guard(() => servers.RenewCertificateAsync(agentId, thumbprint, request.CsrPem, context.CancellationToken));
        return new RenewCertificateResponse { CertificatePem = issued.CertificatePem, ExpiresAt = Timestamp.FromDateTimeOffset(issued.NotAfter) };
    }

    private (Guid, string) Authenticate(ServerCallContext context)
        => AgentCertificateIdentity.Resolve(context.GetHttpContext().Connection.ClientCertificate, ca, clock.UtcNow)
           ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Certificado de cliente ausente ou inválido."));

    private static async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (UnauthorizedAgentException) { throw new RpcException(new Status(StatusCode.PermissionDenied, "Agente não autorizado.")); }
        catch (DomainException ex) { throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message)); }
        catch (ConflictException ex) { throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message)); }
        catch (NotFoundException ex) { throw new RpcException(new Status(StatusCode.NotFound, ex.Message)); }
    }
}
