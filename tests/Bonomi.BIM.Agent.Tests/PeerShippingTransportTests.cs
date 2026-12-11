using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Contracts.Sync;

namespace Bonomi.BIM.Agent.Tests;

/// <summary>
/// Dois agentes com certificados reais de uma CA trocando um backup por mTLS em localhost (SDD §23.5, integração).
/// </summary>
[Trait("Req", "RF085")]
public sealed class PeerShippingTransportTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bim-peer-{Guid.NewGuid():N}");
    private static readonly Guid Group = Guid.NewGuid();
    private readonly Guid _primaryId = Guid.NewGuid(), _secondaryId = Guid.NewGuid();
    private AgentCertificateStore _primary = null!, _secondary = null!;
    private PeerReceiverHost _host = null!;
    private List<SyncAssignment> _assignments = [];
    private string Inbox => Path.Combine(_root, "inbox");

    public async Task InitializeAsync()
    {
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caReq = new CertificateRequest("CN=Test Agent CA", caKey, HashAlgorithmName.SHA256);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        caReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false));
        using var ca = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        _primary = Issue(ca, _primaryId, "p");
        _secondary = Issue(ca, _secondaryId, "s");
        _assignments = [Secondary(Thumb(_primary))];
        _host = new PeerReceiverHost(_secondary, () => _assignments, Inbox, "127.0.0.1", 0);
        await _host.StartAsync(default);
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private AgentCertificateStore Issue(X509Certificate2 ca, Guid agentId, string name)
    {
        var store = new AgentCertificateStore(Path.Combine(_root, name));
        var csr = CertificateRequest.LoadSigningRequestPem(store.CreatePendingCsr(name), HashAlgorithmName.SHA256);
        var req = new CertificateRequest(new X500DistinguishedName($"CN={agentId}"), csr.PublicKey, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2"), new Oid("1.3.6.1.5.5.7.3.1")], true));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        using var cert = req.Create(ca, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30), RandomNumberGenerator.GetBytes(8));
        store.CompletePending(cert.ExportCertificatePem(), ca.ExportCertificatePem());
        return store;
    }

    private static string Thumb(AgentCertificateStore s)
    {
        using var c = s.LoadClientCertificate();
        return c.GetCertHashString(HashAlgorithmName.SHA256);
    }

    private SyncAssignment Secondary(string senderThumb, long generation = 2)
        => new(Group, "LAB", "Secondary", ["LabDb"], [], false, 10, generation, AllowedSenders: [new PeerSender(_primaryId, senderThumb)]);

    private SyncAssignment Primary(string? receiverThumb = null, long generation = 2)
        => new(Group, "LAB", "Primary", ["LabDb"], [], false, 10, generation);

    private ShippingTarget Target(string? thumb = null, Guid? agent = null)
        => new(Guid.NewGuid(), null, $"127.0.0.1:{_host.Port}", agent ?? _secondaryId, thumb ?? Thumb(_secondary));

    private async Task<ShippableBackup> BackupAsync(int size = 700_000)
    {
        var bytes = RandomNumberGenerator.GetBytes(size);
        var dir = Path.Combine(_root, "local");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"LabDb_LOG_{Guid.NewGuid():N}.trn");
        await File.WriteAllBytesAsync(path, bytes);
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new ShippableBackup(new BackupManifest(1, "LabDb", "TransactionLog", Path.GetFileName(path), size, sha, Guid.NewGuid(), 10, 20, 5,
            Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(-3), DateTimeOffset.UtcNow), path);
    }

    [Fact]
    public async Task Primary_ships_a_backup_to_the_secondary_over_mutual_tls()
    {
        var b = await BackupAsync();
        using var shipper = new GrpcPeerShipper(_primary);
        var r = await shipper.ShipAsync(Target(), Primary(), "LabDb", [b], default);

        Assert.Null(r.Error);
        Assert.Equal(1, r.Shipped);
        var arrived = Path.Combine(Inbox, "LabDb", b.Manifest.FileName);
        Assert.Equal(await File.ReadAllBytesAsync(b.LocalPath), await File.ReadAllBytesAsync(arrived));
        Assert.True(File.Exists(arrived + BackupManifest.Extension));

        // Segunda vez: Has diz que já chegou, nada é reenviado.
        Assert.Equal(0, (await shipper.ShipAsync(Target(), Primary(), "LabDb", [b], default)).Shipped);
    }

    [Fact] // SDD §34, D68: produção 11/12, ~1.300 Has por ciclo pelo túnel davam 2 min de atraso.
    public async Task Files_the_secondary_already_confirmed_are_not_asked_again()
    {
        var now = DateTimeOffset.UtcNow;
        var backups = new List<ShippableBackup> { await BackupAsync(1000), await BackupAsync(1000), await BackupAsync(1000) };
        using var shipper = new GrpcPeerShipper(_primary, () => now, recheckEvery: TimeSpan.FromMinutes(10), recheckBatch: 2);

        Assert.Equal(3, (await shipper.ShipAsync(Target(), Primary(), "LabDb", backups, default)).Shipped);
        Assert.Equal(3, shipper.LastHasCalls);

        // Ciclo seguinte com um log novo: só ele é conferido e enviado.
        backups.Add(await BackupAsync(1000));
        Assert.Equal(1, (await shipper.ShipAsync(Target(), Primary(), "LabDb", backups, default)).Shipped);
        Assert.Equal(1, shipper.LastHasCalls);
        Assert.Equal(0, (await shipper.ShipAsync(Target(), Primary(), "LabDb", backups, default)).Shipped);
        Assert.Equal(0, shipper.LastHasCalls);

        // Geração nova (failover): nada do que foi confirmado antes vale.
        _assignments = [Secondary(Thumb(_primary), generation: 3)];
        await shipper.ShipAsync(Target(), Primary(generation: 3), "LabDb", backups, default);
        Assert.Equal(4, shipper.LastHasCalls);
    }

    [Fact] // SDD §36, D71: a reconferência inteira de uma vez gerava picos de 2 min e alertas a cada 10 min.
    public async Task The_periodic_recheck_is_spread_over_cycles_and_never_delays_a_new_file()
    {
        var now = DateTimeOffset.UtcNow;
        var backups = new List<ShippableBackup> { await BackupAsync(1000), await BackupAsync(1000), await BackupAsync(1000), await BackupAsync(1000) };
        using var shipper = new GrpcPeerShipper(_primary, () => now, recheckEvery: TimeSpan.FromMinutes(10), recheckBatch: 2);
        await shipper.ShipAsync(Target(), Primary(), "LabDb", backups, default);

        now = now.AddMinutes(11);
        backups.Add(await BackupAsync(1000));
        // O arquivo novo vai primeiro; da lista antiga, só um lote pequeno é reconferido por ciclo.
        Assert.Equal(1, (await shipper.ShipAsync(Target(), Primary(), "LabDb", backups, default)).Shipped);
        Assert.Equal(3, shipper.LastHasCalls);
        await shipper.ShipAsync(Target(), Primary(), "LabDb", backups, default);
        Assert.Equal(2, shipper.LastHasCalls);
        await shipper.ShipAsync(Target(), Primary(), "LabDb", backups, default);
        Assert.Equal(0, shipper.LastHasCalls);

        // Um arquivo que sumiu do secundário volta quando a reconferência gradual chega nele.
        foreach (var f in Directory.GetFiles(Path.Combine(Inbox, "LabDb"), Path.GetFileName(backups[0].LocalPath) + "*")) File.Delete(f);
        now = now.AddMinutes(11);
        Assert.Equal(1, (await shipper.ShipAsync(Target(), Primary(), "LabDb", backups, default)).Shipped);
    }

    [Fact]
    public async Task Primary_refuses_a_receiver_whose_certificate_is_not_the_pinned_one()
    {
        using var shipper = new GrpcPeerShipper(_primary);
        var r = await shipper.ShipAsync(Target(thumb: "00FF"), Primary(), "LabDb", [await BackupAsync()], default);
        Assert.NotNull(r.Error);
        Assert.Equal(0, r.Shipped);
    }

    [Fact]
    public async Task Receiver_refuses_a_sender_that_is_not_the_current_primary()
    {
        _assignments = [Secondary("OUTRO")];
        using var shipper = new GrpcPeerShipper(_primary);
        var r = await shipper.ShipAsync(Target(), Primary(), "LabDb", [await BackupAsync()], default);
        Assert.Contains("não autorizado", r.Error);
    }

    [Fact]
    public async Task Receiver_refuses_a_former_primary_from_an_older_generation()
    {
        using var shipper = new GrpcPeerShipper(_primary);
        var r = await shipper.ShipAsync(Target(), Primary(generation: 1), "LabDb", [await BackupAsync()], default);
        Assert.Contains("geração", r.Error);
    }
}
