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
}
