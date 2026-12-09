using System.Security.Cryptography.X509Certificates;
using Bonomi.BIM.Application.Agents;
using Bonomi.BIM.Infrastructure.Security;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace Bonomi.BIM.Api.Grpc;

/// <summary>
/// AgentGateway:Port (8443) — HTTP/2 + TLS com certificado de cliente obrigatório.
/// AgentGateway:CaPath / CaPassword — CA persistida (vazio = efêmera, apenas dev/teste).
/// AgentGateway:ServerCertificatePath / ServerCertificatePassword — certificado do servidor (vazio = emitido pela CA para AgentGateway:ServerNames).
/// Http:Port (8080) — REST.
/// </summary>
public static class AgentGatewaySetup
{
    public static WebApplicationBuilder AddAgentGateway(this WebApplicationBuilder builder)
    {
        var cfg = builder.Configuration;
        var caPath = cfg["AgentGateway:CaPath"];
        var ca = string.IsNullOrWhiteSpace(caPath)
            ? AgentCertificateAuthority.CreateEphemeral()
            : AgentCertificateAuthority.LoadOrCreate(caPath, cfg["AgentGateway:CaPassword"]
                ?? throw new InvalidOperationException("AgentGateway:CaPassword é obrigatório quando AgentGateway:CaPath é definido."));

        builder.Services.AddSingleton(ca);
        builder.Services.AddSingleton<IAgentCertificateAuthority>(ca);
        builder.Services.AddGrpc();

        var httpPort = cfg.GetValue("Http:Port", 8080);
        var gatewayPort = cfg.GetValue("AgentGateway:Port", 8443);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.ListenAnyIP(httpPort);
            k.ListenAnyIP(gatewayPort, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                listen.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = LoadServerCertificate(cfg, ca),
                    ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    ClientCertificateValidation = (cert, _, _) => ca.ValidateClientCertificate(cert, DateTimeOffset.UtcNow),
                    SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
                });
            });
        });
        return builder;
    }

    public static void MapAgentGateway(this WebApplication app)
        => app.MapGrpcService<AgentGatewayService>()
              .RequireHost($"*:{app.Configuration.GetValue("AgentGateway:Port", 8443)}");

    private static X509Certificate2 LoadServerCertificate(IConfiguration cfg, AgentCertificateAuthority ca)
    {
        var path = cfg["AgentGateway:ServerCertificatePath"];
        if (!string.IsNullOrWhiteSpace(path))
            return X509CertificateLoader.LoadPkcs12FromFile(path, cfg["AgentGateway:ServerCertificatePassword"]);
        var names = (cfg["AgentGateway:ServerNames"] ?? "localhost").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return ca.IssueServerCertificate(names, DateTimeOffset.UtcNow);
    }
}
