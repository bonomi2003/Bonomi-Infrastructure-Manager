using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Bonomi.BIM.Agent.SqlServer.Sync;

/// <summary>
/// Uma porta em 127.0.0.1 que repassa os bytes ao SQL Server do destino, sem ler o conteúdo (SDD §41, D85).
/// Trocar o destino fecha as conexões que iam para o anterior (D88).
/// </summary>
public sealed class SqlPortForwarder(int port, Action<string>? log = null) : IDisposable
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Destino e o cancelamento de tudo o que foi aberto para ele.</summary>
    private sealed record Route(string? Endpoint, CancellationTokenSource Cancel);

    private volatile Route _route = new(null, new CancellationTokenSource());
    private TcpListener? _listener;
    private string? _listenError;
    private volatile string? _targetError;
    private int _active;
    private bool _disposed;

    public string? Target => _route.Endpoint;
    public IPEndPoint? LocalEndPoint => _listener?.LocalEndpoint as IPEndPoint;
    public int ActiveConnections => Volatile.Read(ref _active);
    public string? Error => _listenError ?? _targetError;

    public void SetTarget(string? endpoint)
    {
        var old = _route;
        if (old.Endpoint == endpoint) return;
        _targetError = null;
        _route = new Route(endpoint, new CancellationTokenSource());
        old.Cancel.Cancel();
    }

    /// <summary>Abre a porta se ainda não estiver aberta. Ocupada por outro programa: guarda o erro e tenta de novo depois.</summary>
    public void EnsureListening()
    {
        if (_disposed || _listener is not null) return;
        var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.Start(512); }
        catch (SocketException ex)
        {
            listener.Dispose();
            var error = $"A porta {port} não abriu: {ex.Message}";
            if (error != _listenError) log?.Invoke($"Endereço SQL fixo: {error}. Nova tentativa a cada ciclo.");
            _listenError = error;
            return;
        }
        _listenError = null;
        _listener = listener;
        _ = AcceptAsync(listener);
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!_disposed)
        {
            Socket client;
            try { client = await listener.AcceptSocketAsync(); }
            catch (Exception) when (_disposed) { return; }
            catch (SocketException) { await Task.Delay(100); continue; } // cliente desistiu ou faltou recurso: a porta continua
            _ = ForwardAsync(client, _route);
        }
    }

    private async Task ForwardAsync(Socket client, Route route)
    {
        Interlocked.Increment(ref _active);
        try
        {
            using var _ = client;
            using var server = new Socket(SocketType.Stream, ProtocolType.Tcp);
            if (!await ConnectAsync(server, route)) return;
            Tune(client);
            Tune(server);
            using var pair = CancellationTokenSource.CreateLinkedTokenSource(route.Cancel.Token);
            await using var a = new NetworkStream(client);
            await using var b = new NetworkStream(server);
            // O TDS não usa meio fechamento: quando um lado termina, os dois fecham.
            var copies = new[] { a.CopyToAsync(b, pair.Token), b.CopyToAsync(a, pair.Token) };
            await Task.WhenAny(copies);
            await pair.CancelAsync();
            await Task.WhenAll(copies);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { /* fim da conexão */ }
        finally { Interlocked.Decrement(ref _active); }
    }

    private async Task<bool> ConnectAsync(Socket server, Route route)
    {
        if (route.Endpoint is not { } endpoint) return false;
        var i = endpoint.LastIndexOf(':');
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(route.Cancel.Token);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await server.ConnectAsync(endpoint[..i], int.Parse(endpoint[(i + 1)..], CultureInfo.InvariantCulture), timeout.Token);
            if (ReferenceEquals(route, _route)) _targetError = null;
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            if (ReferenceEquals(route, _route)) _targetError = $"Sem conexão com {endpoint}: {(ex is SocketException ? ex.Message : "tempo esgotado")}";
            return false;
        }
    }

    private static void Tune(Socket s)
    {
        s.NoDelay = true;
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _listener?.Dispose();
        _listener = null;
        _route.Cancel.Cancel();
    }
}
