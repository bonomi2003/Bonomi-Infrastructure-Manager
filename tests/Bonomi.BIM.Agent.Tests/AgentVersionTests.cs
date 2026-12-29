namespace Bonomi.BIM.Agent.Tests;

public class AgentVersionTests
{
    /// <summary>1.0.0 é o padrão do .NET quando ninguém define a versão: todo agente parecia igual no painel (SDD §42).</summary>
    [Fact]
    public void The_reported_version_is_set_by_the_project_and_not_the_dotnet_default() =>
        Assert.True(System.Version.Parse(AgentWorker.Version) > new System.Version(1, 0, 0), $"versão informada: {AgentWorker.Version}");
}
