using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Contracts.Agents;
using Microsoft.Extensions.Options;

namespace Bonomi.BIM.Agent;

/// <summary>Registra o agente (se necessário) e mantém o ciclo de heartbeat (HeartbeatService, seção 14.1).</summary>
public sealed class AgentWorker(
    IBimClient client, HeartbeatSender sender, AgentIdentityStore store,
    IOptions<AgentOptions> options, ILogger<AgentWorker> logger) : BackgroundService
{
    public static readonly string Version = typeof(AgentWorker).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var identity = await EnsureEnrolledAsync(ct);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.HeartbeatIntervalSeconds));
        do
        {
            try { await sender.SendOnceAsync(identity, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Falha no ciclo de heartbeat; pendências mantidas na fila local.");
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task<AgentIdentity> EnsureEnrolledAsync(CancellationToken ct)
    {
        if (store.Load() is { } existing) return existing;

        var o = options.Value;
        if (o.ServerId == Guid.Empty || string.IsNullOrWhiteSpace(o.EnrollmentToken))
            throw new InvalidOperationException("Agente não registrado: configure Agent__ServerId e Agent__EnrollmentToken.");

        while (true)
        {
            try
            {
                var resp = await client.EnrollAsync(new EnrollAgentRequest(o.ServerId, o.EnrollmentToken, Version), ct);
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
