using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Contracts.Agents;
using Microsoft.Extensions.Options;

namespace Bonomi.BIM.Agent;

/// <summary>
/// Registra o agente (se necessário), escolhe o transporte (gRPC mTLS quando configurado, REST caso contrário),
/// mantém o ciclo de heartbeat e renova o certificado antes de expirar (HeartbeatService, seção 14.1).
/// </summary>
public sealed class AgentWorker(
    IBimClient client, HeartbeatSender sender, AgentIdentityStore store, AgentCertificateStore certificates,
    IOptions<AgentOptions> options, ILogger<AgentWorker> logger) : BackgroundService
{
    public static readonly string Version = typeof(AgentWorker).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var o = options.Value;
        var identity = await EnsureEnrolledAsync(ct);
        if (identity is null) return;

        GrpcAgentGatewayClient? grpc = null;
        IHeartbeatTransport transport;
        if (!string.IsNullOrWhiteSpace(o.GrpcUrl) && certificates.HasCertificate)
        {
            grpc = new GrpcAgentGatewayClient(o.GrpcUrl, certificates);
            transport = grpc;
            logger.LogInformation("Heartbeat via gRPC mTLS em {Url}.", o.GrpcUrl);
        }
        else
        {
            transport = new RestHeartbeatTransport(client, identity);
            logger.LogInformation("Heartbeat via REST (sem certificado mTLS).");
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(o.HeartbeatIntervalSeconds));
        do
        {
            try
            {
                if (grpc is not null && certificates.NeedsRenewal(DateTimeOffset.UtcNow))
                {
                    await grpc.RenewCertificateAsync(certificates, ct);
                    grpc.Dispose();
                    grpc = new GrpcAgentGatewayClient(o.GrpcUrl!, certificates);
                    transport = grpc;
                    logger.LogInformation("Certificado do agente renovado.");
                }
                await sender.SendOnceAsync(transport, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Falha no ciclo de heartbeat; pendências mantidas na fila local.");
            }
        } while (await timer.WaitForNextTickAsync(ct));
        grpc?.Dispose();
    }

    private async Task<AgentIdentity?> EnsureEnrolledAsync(CancellationToken ct)
    {
        if (store.Load() is { } existing) return existing;

        var o = options.Value;
        if (o.ServerId == Guid.Empty || string.IsNullOrWhiteSpace(o.EnrollmentToken))
        {
            logger.LogCritical(
                "Agente não registrado. Informe Agent:ServerId e Agent:EnrollmentToken (variáveis Agent__ServerId e Agent__EnrollmentToken " +
                "ou argumentos --Agent:ServerId=... --Agent:EnrollmentToken=...).");
            return null;
        }

        var csr = string.IsNullOrWhiteSpace(o.GrpcUrl) ? null : certificates.CreatePendingCsr(Environment.MachineName);
        while (true)
        {
            try
            {
                var resp = await client.EnrollAsync(new EnrollAgentRequest(o.ServerId, o.EnrollmentToken, Version, csr), ct);
                if (resp.CertificatePem is not null && resp.CaCertificatePem is not null)
                    certificates.CompletePending(resp.CertificatePem, resp.CaCertificatePem);
                var identity = new AgentIdentity(resp.AgentId, resp.Credential);
                store.Save(identity);
                logger.LogInformation("Agente registrado com identidade {AgentId}.", resp.AgentId);
                return identity;
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning("Registro falhou ({Message}); nova tentativa em 30 s.", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
        }
    }
}
