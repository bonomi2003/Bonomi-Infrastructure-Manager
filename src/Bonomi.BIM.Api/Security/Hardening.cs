using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

namespace Bonomi.BIM.Api.Security;

/// <summary>
/// Correções do pentest interno (SDD §18.5, docs/PENTEST.md):
/// origem real atrás do nginx (só de proxies confiáveis), limite de tentativas nas rotas de autenticação e cabeçalhos de segurança.
/// </summary>
internal static class Hardening
{
    public const string AuthPolicy = "auth";

    public static void AddBimHardening(this WebApplicationBuilder builder)
    {
        var cfg = builder.Configuration;
        builder.Services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.ForwardLimit = 1;
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();
            // Network:TrustedProxies = "172.16.0.0/12,10.0.0.5": só esses podem informar o IP do cliente (padrão: nenhum).
            foreach (var item in (cfg["Network:TrustedProxies"] ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (item.Contains('/')) o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(item));
                else o.KnownProxies.Add(IPAddress.Parse(item));
            }
        });

        var perMinute = cfg.GetValue("Security:AuthRateLimitPerMinute", 20);
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(AuthPolicy, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "desconhecido",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
    }

    public static void UseBimHardening(this WebApplication app)
    {
        app.UseForwardedHeaders();
        // R4 do pentest (SDD §19.4): com o TLS terminado no proxy da homologação/produção, Security:Hsts=true. O navegador
        // ignora o cabeçalho recebido por HTTP, então ele pode ir sempre; fica desligado por padrão para não prender o
        // domínio em HTTPS antes da hora.
        var hsts = app.Configuration.GetValue("Security:Hsts", false)
            ? $"max-age={app.Configuration.GetValue("Security:HstsMaxAgeSeconds", 31_536_000)}" : null;
        app.Use(async (ctx, next) =>
        {
            var h = ctx.Response.Headers;
            h.XContentTypeOptions = "nosniff";
            h.XFrameOptions = "DENY";
            h["Referrer-Policy"] = "no-referrer";
            if (hsts is not null) h.StrictTransportSecurity = hsts;
            // A API só devolve JSON, CSV e Markdown: nada de scripts, estilos ou frames.
            if (!ctx.Request.Path.StartsWithSegments("/hubs")) h.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
            h.CacheControl = ctx.Request.Path.StartsWithSegments("/api") ? "no-store" : h.CacheControl;
            await next();
        });
        app.UseRateLimiter();
    }
}
