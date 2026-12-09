using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Servers;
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
public sealed class AgentGatewayService(ServerService servers, AgentCertificateAuthority ca, IClock clock) : AgentGateway.AgentGatewayBase
{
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
    }
}
