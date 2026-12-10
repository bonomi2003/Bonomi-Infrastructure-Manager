using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Infrastructure.Security;

namespace Bonomi.BIM.Api.Tests;

[Trait("Req", "RF025")]
public sealed class CertificateAuthorityTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bim-ca-{Guid.NewGuid()}");

    internal static string NewCsr(out ECDsa key, string cn = "SQL-01")
    {
        key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest($"CN={cn}", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
    }

    [Fact]
    public void Issues_client_certificate_from_csr_bound_to_agent_id()
    {
        var ca = AgentCertificateAuthority.CreateEphemeral();
        var agentId = Guid.NewGuid();
        var csr = NewCsr(out var key);

        var issued = ca.IssueAgentCertificate(csr, agentId, Now);
        using var cert = X509Certificate2.CreateFromPem(issued.CertificatePem);

        Assert.Equal($"CN={agentId}", cert.Subject);
        Assert.Equal(cert.GetCertHashString(HashAlgorithmName.SHA256), issued.Thumbprint);
        Assert.Equal(Now.AddDays(30).UtcDateTime, cert.NotAfter.ToUniversalTime(), TimeSpan.FromMinutes(1));
        var ekus = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>().ToList();
        Assert.Contains(ekus, o => o.Value == "1.3.6.1.5.5.7.3.2");
        Assert.Contains(ekus, o => o.Value == "1.3.6.1.5.5.7.3.1"); // serverAuth: receptor do envio direto (SDD §23, D18)
        Assert.Equal(key.ExportSubjectPublicKeyInfo(), cert.PublicKey.ExportSubjectPublicKeyInfo()); // chave do agente
        Assert.True(ca.ValidateClientCertificate(cert, Now.AddDays(1)));
    }

    [Fact]
    public void Rejects_certificate_from_another_authority()
    {
        var ca = AgentCertificateAuthority.CreateEphemeral();
        var other = AgentCertificateAuthority.CreateEphemeral();
        var issued = other.IssueAgentCertificate(NewCsr(out _), Guid.NewGuid(), Now);
        using var cert = X509Certificate2.CreateFromPem(issued.CertificatePem);
        Assert.False(ca.ValidateClientCertificate(cert, Now));
    }

    [Fact]
    public void Rejects_expired_certificate()
    {
        var ca = AgentCertificateAuthority.CreateEphemeral();
        var issued = ca.IssueAgentCertificate(NewCsr(out _), Guid.NewGuid(), Now);
        using var cert = X509Certificate2.CreateFromPem(issued.CertificatePem);
        Assert.False(ca.ValidateClientCertificate(cert, Now.AddDays(31)));
    }

    [Fact]
    public void Server_certificate_is_not_accepted_as_client()
    {
        var ca = AgentCertificateAuthority.CreateEphemeral();
        using var server = ca.IssueServerCertificate(["localhost"], Now);
        Assert.True(server.HasPrivateKey);
        Assert.False(ca.ValidateClientCertificate(server, Now));
    }

    [Theory]
    [InlineData("lixo")]
    [InlineData("-----BEGIN CERTIFICATE REQUEST-----\nAAAA\n-----END CERTIFICATE REQUEST-----")]
    public void Invalid_csr_is_rejected(string csr)
        => Assert.Throws<DomainException>(() => AgentCertificateAuthority.CreateEphemeral().IssueAgentCertificate(csr, Guid.NewGuid(), Now));

    [Fact]
    public void Persisted_authority_is_reloaded_and_keeps_validating()
    {
        var path = Path.Combine(_dir, "ca.pfx");
        var first = AgentCertificateAuthority.LoadOrCreate(path, "senha-ca");
        var issued = first.IssueAgentCertificate(NewCsr(out _), Guid.NewGuid(), Now);

        var reloaded = AgentCertificateAuthority.LoadOrCreate(path, "senha-ca");
        using var cert = X509Certificate2.CreateFromPem(issued.CertificatePem);

        Assert.Equal(first.CaCertificatePem, reloaded.CaCertificatePem);
        Assert.True(reloaded.ValidateClientCertificate(cert, Now));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }
}
