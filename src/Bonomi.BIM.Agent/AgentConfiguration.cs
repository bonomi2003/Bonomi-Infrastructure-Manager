using System.Collections;
using Microsoft.Extensions.Configuration;

namespace Bonomi.BIM.Agent;

/// <summary>
/// Configuração do agente fora da pasta do programa (SDD §29, D51): o instalador grava ali e a atualização do binário não a apaga.
/// Linux: /etc/bonomi-agent/agent.json; Windows: %ProgramData%\Bonomi\Agent\agent.json; BIM_AGENT_CONFIG troca o caminho.
/// </summary>
public static class AgentConfiguration
{
    public const string PathVariable = "BIM_AGENT_CONFIG";

    public static string DefaultPath(bool windows, string? programData)
        => windows
            ? Path.Combine(programData ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Bonomi", "Agent", "agent.json")
            : "/etc/bonomi-agent/agent.json";

    public static IConfigurationBuilder AddAgentFile(this IConfigurationBuilder builder, IDictionary? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariables();
        var path = environment[PathVariable] as string;
        if (string.IsNullOrWhiteSpace(path)) path = DefaultPath(OperatingSystem.IsWindows(), null);
        return builder.AddJsonFile(path, optional: true, reloadOnChange: false);
    }
}
