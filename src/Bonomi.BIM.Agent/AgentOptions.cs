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

    public DockerAgentOptions Docker { get; set; } = new();
}

/// <summary>Agent:Docker (SDD §13.4).</summary>
public sealed class DockerAgentOptions
{
    /// <summary>Coleta de inventário (somente leitura).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Executa start/stop/restart. Desligado por padrão (seção 17: privilégios mínimos).</summary>
    public bool AllowOperations { get; set; }

    /// <summary>unix:///var/run/docker.sock ou npipe://./pipe/docker_engine (padrão conforme o sistema).</summary>
    public string? Endpoint { get; set; }

    public int InventoryIntervalSeconds { get; set; } = 15;
}
