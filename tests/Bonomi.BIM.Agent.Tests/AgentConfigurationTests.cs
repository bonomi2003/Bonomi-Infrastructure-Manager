using Bonomi.BIM.Agent;
using Microsoft.Extensions.Configuration;

namespace Bonomi.BIM.Agent.Tests;

public class AgentConfigurationTests
{
    [Fact, Trait("Req", "SDD29")]
    public void Default_path_is_outside_the_program_folder()
    {
        Assert.Equal("/etc/bonomi-agent/agent.json", AgentConfiguration.DefaultPath(windows: false, programData: null));
        Assert.Equal(Path.Combine(@"C:\ProgramData", "Bonomi", "Agent", "agent.json"), AgentConfiguration.DefaultPath(windows: true, programData: @"C:\ProgramData"));
    }

    [Fact, Trait("Req", "SDD29")]
    public void Agent_json_overrides_appsettings_and_env_var_changes_the_path()
    {
        var dir = Directory.CreateTempSubdirectory("bim-agent-cfg");
        var file = Path.Combine(dir.FullName, "agent.json");
        File.WriteAllText(file, """
            { "Agent": { "ServerUrl": "https://bim.exemplo.com.br/", "GrpcUrl": "https://10.8.0.10:8443",
                         "SqlServer": { "ConnectionString": "Server=.;User Id=bim;Password=x" } } }
            """);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Agent:ServerUrl"] = "http://localhost:8080/", ["Agent:HeartbeatIntervalSeconds"] = "10" })
            .AddAgentFile(new Dictionary<string, string?> { [AgentConfiguration.PathVariable] = file })
            .Build();
        var o = config.GetSection(AgentOptions.Section).Get<AgentOptions>()!;
        Assert.Equal("https://bim.exemplo.com.br/", o.ServerUrl);
        Assert.Equal("https://10.8.0.10:8443", o.GrpcUrl);
        Assert.Equal(10, o.HeartbeatIntervalSeconds);
        Assert.StartsWith("Server=.", o.SqlServer.ConnectionString);
    }

    [Fact, Trait("Req", "SDD29")]
    public void Missing_file_is_optional()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Agent:ServerUrl"] = "http://localhost:8080/" })
            .AddAgentFile(new Dictionary<string, string?> { [AgentConfiguration.PathVariable] = "/nao/existe/agent.json" })
            .Build();
        Assert.Equal("http://localhost:8080/", config["Agent:ServerUrl"]);
    }
}
