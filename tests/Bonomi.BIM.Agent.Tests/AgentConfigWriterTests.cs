using System.Text.Json.Nodes;
using Bonomi.BIM.Agent;
using Microsoft.Extensions.Configuration;

namespace Bonomi.BIM.Agent.Tests;

public class AgentConfigWriterTests
{
    private static string TempFile() => Path.Combine(Directory.CreateTempSubdirectory("bim-cfg").FullName, "sub", "agent.json");

    [Fact, Trait("Req", "SDD29")]
    public void Creates_nested_file_that_binds_to_agent_options()
    {
        var path = TempFile();
        AgentConfigWriter.Apply(path, [
            "Agent:ServerUrl=https://bim.exemplo.com.br/", "Agent:ServerId=6a1b6b2e-6f1c-4b9a-9a55-2f1e8f0b7c11", "Agent:EnrollmentToken=tok=en",
            "Agent:SqlServer:ConnectionString=Server=.;User Id=bim;Password=p@ss;", "Agent:SqlServer:ShippingRoots:0=D:\\BIM", "Agent:Peer:Port=8444"]);

        var o = new ConfigurationBuilder().AddJsonFile(path).Build().GetSection("Agent").Get<AgentOptions>()!;
        Assert.Equal("https://bim.exemplo.com.br/", o.ServerUrl);
        Assert.Equal(Guid.Parse("6a1b6b2e-6f1c-4b9a-9a55-2f1e8f0b7c11"), o.ServerId);
        Assert.Equal("tok=en", o.EnrollmentToken);
        Assert.Equal("Server=.;User Id=bim;Password=p@ss;", o.SqlServer.ConnectionString);
        Assert.Equal(["D:\\BIM"], o.SqlServer.ShippingRoots);
        Assert.Equal(8444, o.Peer.Port);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact, Trait("Req", "SDD29")]
    public void Rerun_merges_and_keeps_what_was_not_given()
    {
        var path = TempFile();
        AgentConfigWriter.Apply(path, ["Agent:ServerUrl=https://a/", "Agent:SqlServer:ConnectionString=Server=x", "Agent:GrpcUrl=https://10.8.0.10:8443"]);
        AgentConfigWriter.Apply(path, ["Agent:ServerUrl=https://b/", "Agent:SqlServer:BackupDirectory=D:\\Backups"]);

        var json = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("https://b/", (string?)json["Agent"]!["ServerUrl"]);
        Assert.Equal("Server=x", (string?)json["Agent"]!["SqlServer"]!["ConnectionString"]);
        Assert.Equal("D:\\Backups", (string?)json["Agent"]!["SqlServer"]!["BackupDirectory"]);
        Assert.Equal("https://10.8.0.10:8443", (string?)json["Agent"]!["GrpcUrl"]);
    }

    [Fact, Trait("Req", "SDD29")]
    public void Empty_value_removes_the_key()
    {
        var path = TempFile();
        AgentConfigWriter.Apply(path, ["Agent:EnrollmentToken=abc", "Agent:ServerUrl=https://a/"]);
        AgentConfigWriter.Apply(path, ["Agent:EnrollmentToken="]);
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Null(json["Agent"]!["EnrollmentToken"]);
        Assert.Equal("https://a/", (string?)json["Agent"]!["ServerUrl"]);
    }

    [Theory, Trait("Req", "SDD29")]
    [InlineData("sem-igual")]
    [InlineData("=valor")]
    [InlineData("Outro:Chave=1")]
    [InlineData("Agent::X=1")]
    public void Invalid_settings_are_refused(string setting)
        => Assert.Throws<ArgumentException>(() => AgentConfigWriter.Apply(TempFile(), [setting]));
}
