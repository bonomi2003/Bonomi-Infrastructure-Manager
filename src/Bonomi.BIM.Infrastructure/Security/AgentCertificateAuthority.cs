using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Bonomi.BIM.Application.Agents;
using Bonomi.BIM.Domain;

namespace Bonomi.BIM.Infrastructure.Security;

/// <summary>
/// Autoridade certificadora interna do BIM (SDD §12.5). Emite certificados de cliente para agentes a partir de CSR
/// (a chave privada do agente nunca sai do servidor monitorado) e certificados de servidor para o endpoint gRPC.
/// </summary>
public sealed class AgentCertificateAuthority : IAgentCertificateAuthority
{
    public static readonly TimeSpan AgentCertificateValidity = TimeSpan.FromDays(30);
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    private readonly X509Certificate2 _ca;

    private AgentCertificateAuthority(X509Certificate2 ca)
    {
        if (!ca.HasPrivateKey) throw new InvalidOperationException("Certificado da CA sem chave privada.");
        _ca = ca;
    }

    public X509Certificate2 Certificate => _ca;
    public string CaCertificatePem => _ca.ExportCertificatePem();

    public static AgentCertificateAuthority CreateEphemeral() => new(CreateRoot());

    /// <summary>Carrega a CA do PFX ou cria e persiste uma nova (permissão restrita ao dono no Linux).</summary>
    public static AgentCertificateAuthority LoadOrCreate(string pfxPath, string password)
    {
        if (File.Exists(pfxPath))
            return new(X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password, X509KeyStorageFlags.Exportable));

        var root = CreateRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(pfxPath))!);
        File.WriteAllBytes(pfxPath, root.Export(X509ContentType.Pkcs12, password));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(pfxPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return new(X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password, X509KeyStorageFlags.Exportable));
    }

    public IssuedCertificate IssueAgentCertificate(string csrPem, Guid agentId, DateTimeOffset now)
    {
        CertificateRequest csr;
        try
        {
            // Verifica a assinatura do CSR (prova de posse da chave privada).
            csr = CertificateRequest.LoadSigningRequestPem(csrPem, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new DomainException("CSR inválido.");
        }

        var request = new CertificateRequest(new X500DistinguishedName($"CN={agentId}"), csr.PublicKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        // clientAuth (canal com o BIM e envio ao par) + serverAuth (receptor do envio direto entre agentes, SDD §23).
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ClientAuthOid), new Oid(ServerAuthOid)], true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(_ca, true, false));

        var notAfter = now.Add(AgentCertificateValidity);
        using var cert = request.Create(_ca, now.AddMinutes(-5), notAfter, NewSerial());
        return new IssuedCertificate(cert.ExportCertificatePem(), cert.GetCertHashString(HashAlgorithmName.SHA256), notAfter);
    }

    public X509Certificate2 IssueServerCertificate(IEnumerable<string> names, DateTimeOffset now)
    {
        var list = names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList();
        if (list.Count == 0) list.Add("localhost");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={list[0]}", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var n in list)
        {
            if (System.Net.IPAddress.TryParse(n, out var ip)) san.AddIpAddress(ip);
            else san.AddDnsName(n);
        }
        if (list.Contains("localhost")) san.AddIpAddress(System.Net.IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuthOid)], true));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(_ca, true, false));

        using var cert = request.Create(_ca, now.AddMinutes(-5), now.AddDays(365), NewSerial());
        using var withKey = cert.CopyWithPrivateKey(key);
        // Reimportar via PKCS#12 evita problemas do SslStream com chaves efêmeras no Windows.
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>Cadeia até esta CA, dentro da validade, com EKU clientAuth.</summary>
    public bool ValidateClientCertificate(X509Certificate2 certificate, DateTimeOffset now)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // revogação via thumbprint vigente (domínio)
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        chain.ChainPolicy.VerificationTimeIgnored = false;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthOid));
        return chain.Build(certificate)
               && chain.ChainElements[^1].Certificate.Thumbprint == _ca.Thumbprint;
    }

    private static X509Certificate2 CreateRoot()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var request = new CertificateRequest("CN=Bonomi BIM Agent CA, O=Bonomi Sistemas", key, HashAlgorithmName.SHA384);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        return X509CertificateLoader.LoadPkcs12(root.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    private static byte[] NewSerial()
    {
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F; // positivo
        return serial;
    }
}
