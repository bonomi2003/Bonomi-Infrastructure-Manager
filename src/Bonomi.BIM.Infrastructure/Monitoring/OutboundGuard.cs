using System.Net;
using System.Net.Sockets;

namespace Bonomi.BIM.Infrastructure.Monitoring;

/// <summary>
/// Proteção contra SSRF nas conexões que o BIM abre por pedido de usuário (health checks e webhooks, SDD §18.5, D17).
/// Metadados de nuvem, link-local, multicast e endereços não especificados ficam sempre bloqueados; loopback e redes
/// privadas só quando <c>allowPrivate</c> (Monitoring:AllowPrivateTargets, padrão true porque as aplicações do MVP ficam
/// na rede privada). A checagem é feita no IP resolvido, na hora de conectar (vale também para nomes DNS).
/// </summary>
public static class OutboundGuard
{
    public const string BlockedMessage = "Destino bloqueado pela proteção contra SSRF";

    public static bool IsBlocked(IPAddress ip, bool allowPrivate)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 169 && b[1] == 254) return true;                 // link-local / metadados (169.254.169.254)
            if (b[0] == 100 && b[1] == 100 && b[2] == 100 && b[3] == 200) return true; // metadados Alibaba
            if (b[0] == 0 || b[0] >= 224) return true;                    // "esta rede", multicast, reservado
            if (!allowPrivate && (IPAddress.IsLoopback(ip) || b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                                  || (b[0] == 100 && b[1] is >= 64 and <= 127)))
                return true;
            return false;
        }
        if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return true;
        if (ip.Equals(IPAddress.Parse("fd00:ec2::254"))) return true;     // metadados AWS por IPv6
        if (!allowPrivate && (IPAddress.IsLoopback(ip) || ip.IsIPv6UniqueLocal)) return true;
        return false;
    }

    /// <summary>ConnectCallback do SocketsHttpHandler: resolve, filtra e conecta no primeiro endereço permitido.</summary>
    public static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> ConnectCallback(bool allowPrivate) => async (ctx, ct) =>
    {
        var host = ctx.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        var allowed = addresses.Where(a => !IsBlocked(a, allowPrivate)).ToList();
        if (allowed.Count == 0) throw new HttpRequestException($"{BlockedMessage}: {host}.");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed.ToArray(), ctx.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    };

    public static SocketsHttpHandler Handler(bool allowPrivate) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = ConnectCallback(allowPrivate),
    };
}
