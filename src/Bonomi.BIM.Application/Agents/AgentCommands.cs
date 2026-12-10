using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.Application.Agents;

public interface IAgentCommandRepository
{
    Task AddAsync(AgentCommand command, CancellationToken ct);
    Task<AgentCommand?> GetAsync(Guid id, CancellationToken ct);
    Task<AgentCommand?> FindByIdempotencyKeyAsync(Guid agentId, string key, CancellationToken ct);
    Task<IReadOnlyList<AgentCommand>> ListPendingAsync(Guid agentId, int take, CancellationToken ct);
    Task<int> CountPendingAsync(Guid agentId, DateTimeOffset now, CancellationToken ct);
    Task<IReadOnlyList<AgentCommand>> ListRecentAsync(Guid? agentId, int take, CancellationToken ct);
    Task<IReadOnlyList<AgentCommand>> ListByTypeAsync(Guid agentId, AgentCommandType type, string target, int take, CancellationToken ct);
}

public static class AgentAuthentication
{
    /// <summary>Agente autenticado pelo thumbprint vigente do certificado mTLS (SDD §12.5).</summary>
    public static async Task<Server> AuthenticateCertificateAsync(this IServerRepository repository, Guid agentId, string thumbprint, DateTimeOffset now, CancellationToken ct)
    {
        var server = await repository.GetByAgentIdAsync(agentId, ct);
        if (server?.Agent is null || !server.Agent.AcceptsCertificate(thumbprint, now))
            throw new UnauthorizedAgentException();
        return server;
    }
}
