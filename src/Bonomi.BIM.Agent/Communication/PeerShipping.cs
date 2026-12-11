using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Grpc.Peer;
using Bonomi.BIM.Contracts.Sync;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace Bonomi.BIM.Agent.Communication;

/// <summary>Identidade de um agente pelo certificado: CN = id do agente, thumbprint SHA-256 (como o BIM fixa).</summary>
internal static class PeerIdentity
{
    public static string Thumbprint(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

    public static Guid? AgentId(X509Certificate2 cert)
        => Guid.TryParse(cert.GetNameInfo(X509NameType.SimpleName, false), out var id) ? id : null;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const int ChunkSize = 256 * 1024;
}

/// <summary>Certificado do agente relido do disco quando muda (renovação sem reiniciar o receptor).</summary>
internal sealed class AgentCertificateProvider(AgentCertificateStore store)
{
    private X509Certificate2? _current;
    private DateTime _loadedAt;
    private readonly Lock _gate = new();

    public X509Certificate2 Current
    {
        get
        {
            lock (_gate)
            {
                var stamp = store.CertificateWrittenAt;
                if (_current is null || stamp != _loadedAt)
                {
                    _current = store.LoadClientCertificate();
                    _loadedAt = stamp;
                }
                return _current;
            }
        }
    }
}

/// <summary>
/// Receptor do envio direto entre agentes (SDD §23, D14): Kestrel com HTTP/2 + TLS, certificado de cliente obrigatório e
/// emitido pela CA do BIM. Quem pode entregar (thumbprint fixado, geração) é decidido pelo <see cref="PeerInbox"/>.
/// </summary>
public sealed class PeerReceiverHost(AgentCertificateStore store, Func<IReadOnlyList<SyncAssignment>> assignments, string inbox,
    string bind, int port) : IAsyncDisposable
{
    private WebApplication? _app;

    public int Port { get; private set; }

    public async Task StartAsync(CancellationToken ct)
    {
        var certificates = new AgentCertificateProvider(store);
        var ca = store.LoadCaCertificate();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = null; // backups grandes chegam em blocos de 256 KB
            k.Listen(IPAddress.Parse(bind), port, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                listen.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificateSelector = (_, _) => certificates.Current,
                    ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    ClientCertificateValidation = (cert, _, _) => AgentCertificateStore.IsIssuedBy(cert, ca)
                });
            });
        });
        builder.Services.AddGrpc(o => o.MaxReceiveMessageSize = 1024 * 1024);
        builder.Services.AddSingleton(new PeerInbox(assignments, inbox));
        _app = builder.Build();
        _app.MapGrpcService<PeerShippingService>();
        await _app.StartAsync(ct);
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        Port = new Uri(address).Port;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}

/// <summary>Serviço gRPC do receptor: identifica o remetente pelo certificado e entrega ao <see cref="PeerInbox"/>.</summary>
internal sealed class PeerShippingService(PeerInbox inbox) : PeerShipping.PeerShippingBase
{
    private static (Guid Agent, string Thumb) Sender(ServerCallContext context)
    {
        var cert = context.GetHttpContext().Connection.ClientCertificate
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Certificado de cliente ausente."));
        var id = PeerIdentity.AgentId(cert) ?? throw new RpcException(new Status(StatusCode.PermissionDenied, "Certificado sem id de agente."));
        return (id, PeerIdentity.Thumbprint(cert));
    }

    public override async Task<PeerHasReply> Has(PeerHasRequest request, ServerCallContext context)
    {
        var (agent, thumb) = Sender(context);
        if (!Guid.TryParse(request.GroupId, out var group)) throw new RpcException(new Status(StatusCode.InvalidArgument, "Grupo inválido."));
        try
        {
            return new PeerHasReply
            {
                Exists = await inbox.HasAsync(group, request.Generation, request.Database, request.FileName, request.Sha256, agent, thumb, context.CancellationToken)
            };
        }
        catch (PeerRejectedException ex) { throw new RpcException(new Status(StatusCode.PermissionDenied, ex.Message)); }
    }

    public override async Task<PeerShipReply> Ship(IAsyncStreamReader<PeerShipChunk> requestStream, ServerCallContext context)
    {
        var (agent, thumb) = Sender(context);
        var ct = context.CancellationToken;
        if (!await requestStream.MoveNext(ct) || requestStream.Current.PartCase != PeerShipChunk.PartOneofCase.Header)
            return new PeerShipReply { Ok = false, Error = "A primeira mensagem deve ser o cabeçalho." };
        var h = requestStream.Current.Header;
        BackupManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<BackupManifest>(h.ManifestJson, PeerIdentity.Json); }
        catch (JsonException) { manifest = null; }
        if (manifest is null || !Guid.TryParse(h.GroupId, out var group)) return new PeerShipReply { Ok = false, Error = "Cabeçalho inválido." };

        var pipe = new Pipe();
        var pump = Task.Run(async () =>
        {
            try
            {
                while (await requestStream.MoveNext(ct))
                    if (requestStream.Current.PartCase == PeerShipChunk.PartOneofCase.Data)
                        await pipe.Writer.WriteAsync(requestStream.Current.Data.Memory, ct);
                await pipe.Writer.CompleteAsync();
            }
            catch (Exception ex) { await pipe.Writer.CompleteAsync(ex); }
        }, ct);
        try
        {
            await inbox.ReceiveAsync(new PeerShipHeader(group, h.Generation, manifest), pipe.Reader.AsStream(), agent, thumb, ct);
            await pump;
            return new PeerShipReply { Ok = true };
        }
        catch (PeerRejectedException ex)
        {
            await pipe.Reader.CompleteAsync();
            return new PeerShipReply { Ok = false, Error = ex.Message };
        }
    }
}

/// <summary>
/// Cliente do envio direto (SDD §23): mTLS com o certificado do agente e o receptor fixado pelo BIM (CN e thumbprint
/// vigentes). Pergunta antes (<c>Has</c>) e só manda o que falta, em ordem de término do backup.
/// SDD §34 (D68): lembra o que o secundário já confirmou (por destino, grupo, geração, arquivo e SHA-256) e não
/// pergunta de novo. SDD §36 (D71): a reconferência é gradual. Arquivos novos vão sempre primeiro; depois, no máximo
/// <c>recheckBatch</c> confirmações mais antigas que <c>recheckEvery</c> são conferidas de novo por ciclo.
/// </summary>
public sealed class GrpcPeerShipper(AgentCertificateStore store, Func<DateTimeOffset>? clock = null, TimeSpan? recheckEvery = null,
    int recheckBatch = GrpcPeerShipper.DefaultRecheckBatch) : IPeerShipper, IDisposable
{
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan TransferTimeout = TimeSpan.FromHours(1);
    public static readonly TimeSpan DefaultRecheck = TimeSpan.FromMinutes(10);
    public const int DefaultRecheckBatch = 20;

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly TimeSpan _recheck = recheckEvery ?? DefaultRecheck;
    private readonly int _recheckBatch = Math.Max(1, recheckBatch);
    private readonly Dictionary<string, DateTimeOffset> _confirmed = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>Quantas perguntas <c>Has</c> o último <see cref="ShipAsync"/> fez (diagnóstico e testes).</summary>
    public int LastHasCalls { get; private set; }

    private static string Scope(ShippingTarget t, SyncAssignment a, string database) =>
        $"{t.AgentEndpoint}|{t.PeerThumbprint}|{a.GroupId}|{a.Generation}|{database}|";

    private void Confirm(string key) { lock (_gate) _confirmed[key] = _clock(); }

    /// <summary>Novos primeiro (por término); depois um lote das confirmações vencidas, as mais antigas antes.</summary>
    private List<(ShippableBackup Backup, string Key)> Plan(string scope, IReadOnlyList<ShippableBackup> backups)
    {
        lock (_gate)
        {
            var now = _clock();
            var all = backups.OrderBy(b => b.Manifest.FinishedAt).Select(b => (Backup: b, Key: $"{scope}{b.Manifest.FileName}|{b.Manifest.Sha256}")).ToList();
            var current = all.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in _confirmed.Keys.Where(k => k.StartsWith(scope, StringComparison.Ordinal) && !current.Contains(k)).ToList())
                _confirmed.Remove(gone);
            var fresh = all.Where(x => !_confirmed.ContainsKey(x.Key));
            var stale = all.Where(x => _confirmed.TryGetValue(x.Key, out var at) && now - at >= _recheck)
                .OrderBy(x => _confirmed[x.Key]).ThenBy(x => x.Backup.Manifest.FinishedAt).Take(_recheckBatch);
            return fresh.Concat(stale).ToList();
        }
    }

    public async Task<ShipResult> ShipAsync(ShippingTarget target, SyncAssignment assignment, string database, IReadOnlyList<ShippableBackup> backups,
        CancellationToken ct)
    {
        var shipped = 0;
        LastHasCalls = 0;
        var plan = Plan(Scope(target, assignment, database), backups);
        if (plan.Count == 0) return new ShipResult(0, null);
        using var clientCert = store.LoadClientCertificate();
        using var ca = store.LoadCaCertificate();
        var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) };
        handler.SslOptions.ClientCertificates = new X509CertificateCollection { clientCert };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
            (errors & SslPolicyErrors.RemoteCertificateNotAvailable) == 0
            && cert is X509Certificate2 server
            && AgentCertificateStore.IsIssuedBy(server, ca)
            && string.Equals(PeerIdentity.Thumbprint(server), target.PeerThumbprint, StringComparison.OrdinalIgnoreCase)
            && PeerIdentity.AgentId(server) == target.PeerAgentId;
        using var channel = GrpcChannel.ForAddress($"https://{target.AgentEndpoint}", new GrpcChannelOptions
        {
            HttpHandler = handler, DisposeHttpClient = true, MaxSendMessageSize = 1024 * 1024
        });
        var client = new PeerShipping.PeerShippingClient(channel);
        try
        {
            foreach (var (b, key) in plan)
            {
                LastHasCalls++;
                var has = await client.HasAsync(new PeerHasRequest
                {
                    GroupId = assignment.GroupId.ToString(), Generation = assignment.Generation, Database = database,
                    FileName = b.Manifest.FileName, Sha256 = b.Manifest.Sha256
                }, deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);
                if (has.Exists) { Confirm(key); continue; }

                using var call = client.Ship(deadline: DateTime.UtcNow.Add(TransferTimeout), cancellationToken: ct);
                await call.RequestStream.WriteAsync(new PeerShipChunk
                {
                    Header = new PeerShipHeaderMessage
                    {
                        GroupId = assignment.GroupId.ToString(), Generation = assignment.Generation,
                        ManifestJson = JsonSerializer.Serialize(b.Manifest, PeerIdentity.Json)
                    }
                }, ct);
                await using (var file = new FileStream(b.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                {
                    var buffer = new byte[PeerIdentity.ChunkSize];
                    int read;
                    while ((read = await file.ReadAsync(buffer, ct)) > 0)
                        await call.RequestStream.WriteAsync(new PeerShipChunk { Data = ByteString.CopyFrom(buffer, 0, read) }, ct);
                }
                await call.RequestStream.CompleteAsync();
                var reply = await call.ResponseAsync;
                if (!reply.Ok) return new ShipResult(shipped, reply.Error);
                Confirm(key);
                shipped++;
            }
            return new ShipResult(shipped, null);
        }
        catch (RpcException ex) when (!ct.IsCancellationRequested)
        {
            return new ShipResult(shipped, string.IsNullOrWhiteSpace(ex.Status.Detail) ? ex.Status.StatusCode.ToString() : ex.Status.Detail);
        }
        catch (IOException ex)
        {
            return new ShipResult(shipped, $"Arquivo local indisponível: {ex.Message}");
        }
    }

    public void Dispose() { }
}
