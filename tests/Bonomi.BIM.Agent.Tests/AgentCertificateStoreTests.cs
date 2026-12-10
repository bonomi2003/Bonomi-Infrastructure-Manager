using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Bonomi.BIM.Agent.Communication;

namespace Bonomi.BIM.Agent.Tests;

[Trait("Req", "RF025")]
public sealed class AgentCertificateStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bim-certs-{Guid.NewGuid()}");

    private static (string certPem, string caPem) SignWithTestCa(string csrPem, DateTimeOffset notAfter, params string[] ekus)
    {
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caReq = new CertificateRequest("CN=Test CA", caKey, HashAlgorithmName.SHA256);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var csr = CertificateRequest.LoadSigningRequestPem(csrPem, HashAlgorithmName.SHA256);
        var req = new CertificateRequest(new X500DistinguishedName("CN=agent"), csr.PublicKey, HashAlgorithmName.SHA256);
        if (ekus.Length > 0)
        {
            var oids = new OidCollection();
            foreach (var e in ekus) oids.Add(new Oid(e));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(oids, true));
        }
        using var cert = req.Create(ca, DateTimeOffset.UtcNow.AddMinutes(-1), notAfter, [1, 2, 3]);
        return (cert.ExportCertificatePem(), ca.ExportCertificatePem());
    }

    [Fact]
    public void Pending_key_and_csr_are_generated_and_kept_until_certificate_arrives()
    {
        var store = new AgentCertificateStore(_dir);
        var csr = store.CreatePendingCsr("SQL-01");

        Assert.StartsWith("-----BEGIN CERTIFICATE REQUEST-----", csr);
        var parsed = CertificateRequest.LoadSigningRequestPem(csr, HashAlgorithmName.SHA256);
        Assert.Equal("CN=SQL-01", parsed.SubjectName.Name);
        Assert.False(store.HasCertificate);
    }

    [Fact]
    public void Saved_certificate_is_loaded_with_private_key()
    {
        var store = new AgentCertificateStore(_dir);
        var (cert, ca) = SignWithTestCa(store.CreatePendingCsr("SQL-01"), DateTimeOffset.UtcNow.AddDays(30));
        store.CompletePending(cert, ca);

        var reopened = new AgentCertificateStore(_dir);
        Assert.True(reopened.HasCertificate);
        using var client = reopened.LoadClientCertificate();
        Assert.True(client.HasPrivateKey);
        Assert.Equal("CN=Test CA", reopened.LoadCaCertificate().Subject);
    }

    [Fact]
    public void Private_key_file_is_owner_only_on_unix()
    {
        if (OperatingSystem.IsWindows()) return;
        var store = new AgentCertificateStore(_dir);
        var (cert, ca) = SignWithTestCa(store.CreatePendingCsr("x"), DateTimeOffset.UtcNow.AddDays(30));
        store.CompletePending(cert, ca);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, "agent.key")));
    }

    [Theory]
    [InlineData(30, false)]
    [InlineData(5, true)]
    public void Needs_renewal_when_close_to_expiration(int daysLeft, bool expected)
    {
        var store = new AgentCertificateStore(_dir);
        var (cert, ca) = SignWithTestCa(store.CreatePendingCsr("x"), DateTimeOffset.UtcNow.AddDays(daysLeft));
        store.CompletePending(cert, ca);
        Assert.Equal(expected, store.NeedsRenewal(DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Certificate_without_server_auth_is_renewed_for_the_peer_receiver(bool serverAuth, bool expected)
    {
        // SDD §23.2, D18: certificados antigos só tinham clientAuth; o receptor precisa de serverAuth.
        var store = new AgentCertificateStore(_dir);
        var ekus = serverAuth ? new[] { "1.3.6.1.5.5.7.3.2", "1.3.6.1.5.5.7.3.1" } : new[] { "1.3.6.1.5.5.7.3.2" };
        var (cert, ca) = SignWithTestCa(store.CreatePendingCsr("x"), DateTimeOffset.UtcNow.AddDays(30), ekus);
        store.CompletePending(cert, ca);
        Assert.Equal(expected, store.NeedsRenewal(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Server_certificate_is_trusted_only_if_issued_by_pinned_ca()
    {
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caReq = new CertificateRequest("CN=Pinned CA", caKey, HashAlgorithmName.SHA256);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var serverCert = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256)
            .Create(ca, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1), [9]);
        using var rogue = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));

        Assert.True(AgentCertificateStore.IsIssuedBy(serverCert, ca));
        Assert.False(AgentCertificateStore.IsIssuedBy(rogue, ca));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }
}
