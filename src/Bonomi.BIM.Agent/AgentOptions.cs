namespace Bonomi.BIM.Agent;

public sealed class AgentOptions
{
    public const string Section = "Agent";
    public string ServerUrl { get; set; } = "http://localhost:8080/";
    public Guid ServerId { get; set; }
    public string? EnrollmentToken { get; set; }
    public string StateDirectory { get; set; } = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Bonomi", "Agent")
        : "/var/lib/bonomi-agent";
    public int HeartbeatIntervalSeconds { get; set; } = 10;

    /// <summary>Endereço do AgentGateway gRPC (ex.: https://bim-01:8443). Se definido, o agente usa mTLS.</summary>
    public string? GrpcUrl { get; set; }
}
