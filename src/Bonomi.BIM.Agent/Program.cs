using Bonomi.BIM.Agent;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Agent.Metrics;
using Bonomi.BIM.Agent.Queue;
using Microsoft.Extensions.Options;

// Instalador (SDD §29): "configure [--config caminho] Agent:Chave=valor ..." grava o agent.json e sai.
if (args.Length > 0 && args[0] == "configure")
{
    var rest = args.Skip(1).ToList();
    var path = AgentConfiguration.DefaultPath(OperatingSystem.IsWindows(), null);
    var i = rest.IndexOf("--config");
    if (i >= 0 && i + 1 < rest.Count) { path = rest[i + 1]; rest.RemoveRange(i, 2); }
    try { AgentConfigWriter.Apply(path, rest); Console.WriteLine($"Configuração gravada em {path}."); return 0; }
    catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 2; }
}

var builder = Host.CreateApplicationBuilder(args);
// agent.json gravado pelo instalador (SDD §29, D51); a linha de comando continua valendo por último.
builder.Configuration.AddAgentFile();
builder.Configuration.AddCommandLine(args);
builder.Services.AddWindowsService(o => o.ServiceName = "Bonomi Infrastructure Agent");
builder.Services.AddSystemd();
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection(AgentOptions.Section));

builder.Services.AddHttpClient<IBimClient, BimHttpClient>((sp, http) =>
{
    http.BaseAddress = new Uri(sp.GetRequiredService<IOptions<AgentOptions>>().Value.ServerUrl);
    http.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<IMetricsCollector, SystemMetricsCollector>();
builder.Services.AddSingleton<ILocalQueue>(sp =>
    new SqliteLocalQueue(Path.Combine(sp.GetRequiredService<IOptions<AgentOptions>>().Value.StateDirectory, "queue.db")));
builder.Services.AddSingleton(sp => new AgentIdentityStore(sp.GetRequiredService<IOptions<AgentOptions>>().Value.StateDirectory));
builder.Services.AddSingleton(sp => new AgentCertificateStore(
    Path.Combine(sp.GetRequiredService<IOptions<AgentOptions>>().Value.StateDirectory, "certs")));
builder.Services.AddSingleton(sp => new HeartbeatSender(
    sp.GetRequiredService<IMetricsCollector>(), sp.GetRequiredService<ILocalQueue>(), AgentWorker.Version));
builder.Services.AddHostedService<AgentWorker>();

builder.Build().Run();
return 0;

// O agente usa ASP.NET só para o recebedor direto (SDD §23); Program fica interno para não colidir com o da API nos testes.
internal partial class Program;
