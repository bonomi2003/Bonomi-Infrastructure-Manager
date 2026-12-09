using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Bonomi.BIM.Contracts.Agents;

namespace Bonomi.BIM.Agent.Communication;

public sealed record AgentIdentity(Guid AgentId, string Credential);

public interface IBimClient
{
    Task<EnrollAgentResponse> EnrollAsync(EnrollAgentRequest request, CancellationToken ct);
    Task<HeartbeatResponse> SendHeartbeatAsync(AgentIdentity identity, HeartbeatRequest request, CancellationToken ct);
}

/// <summary>Cliente HTTP do BIM central (incremento 1). Substituído por gRPC mTLS no sprint 2.</summary>
public sealed class BimHttpClient(HttpClient http) : IBimClient
{
    public async Task<EnrollAgentResponse> EnrollAsync(EnrollAgentRequest request, CancellationToken ct)
    {
        var resp = await http.PostAsJsonAsync("api/v1/agents/enroll", request, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<EnrollAgentResponse>(ct))!;
    }

    public async Task<HeartbeatResponse> SendHeartbeatAsync(AgentIdentity identity, HeartbeatRequest request, CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"api/v1/agents/{identity.AgentId}/heartbeat")
        {
            Content = JsonContent.Create(request)
        };
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", identity.Credential);
        var resp = await http.SendAsync(msg, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<HeartbeatResponse>(ct))!;
    }
}

/// <summary>Persiste a identidade do agente no diretório de estado (permissão restrita no Linux).</summary>
public sealed class AgentIdentityStore(string stateDirectory)
{
    private string FilePath => Path.Combine(stateDirectory, "identity.json");

    public AgentIdentity? Load()
        => File.Exists(FilePath) ? JsonSerializer.Deserialize<AgentIdentity>(File.ReadAllText(FilePath)) : null;

    public void Save(AgentIdentity identity)
    {
        Directory.CreateDirectory(stateDirectory);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(identity));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
