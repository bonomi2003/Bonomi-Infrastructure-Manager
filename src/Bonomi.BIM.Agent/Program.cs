using Bonomi.BIM.Agent;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Agent.Metrics;
using Bonomi.BIM.Agent.Queue;
using Microsoft.Extensions.Options;

var builder = Host.CreateApplicationBuilder(args);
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

// O agente usa ASP.NET só para o recebedor direto (SDD §23); Program fica interno para não colidir com o da API nos testes.
internal partial class Program;
