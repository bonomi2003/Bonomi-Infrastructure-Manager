using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Bonomi.BIM.Agent.Communication;

/// <summary>
/// Chave privada e certificados mTLS do agente no diretório de estado (SDD §12.5).
/// A chave é gerada localmente e nunca é enviada ao BIM: só o CSR sai do servidor.
/// </summary>
public sealed class AgentCertificateStore(string directory)
{
    public static readonly TimeSpan RenewalWindow = TimeSpan.FromDays(7);

    private string PendingKey => Path.Combine(directory, "pending.key");
    private string KeyPath => Path.Combine(directory, "agent.key");
    private string CertPath => Path.Combine(directory, "agent.crt");
    private string CaPath => Path.Combine(directory, "ca.crt");

    public bool HasCertificate => File.Exists(CertPath) && File.Exists(KeyPath) && File.Exists(CaPath);

    /// <summary>Gera nova chave ECDSA P-256 (pendente até o certificado chegar) e devolve o CSR em PEM.</summary>
    public string CreatePendingCsr(string commonName)
    {
        Directory.CreateDirectory(directory);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        WriteSecret(PendingKey, key.ExportPkcs8PrivateKeyPem());
        return new CertificateRequest(new X500DistinguishedName($"CN={commonName}"), key, HashAlgorithmName.SHA256)
            .CreateSigningRequestPem();
    }

    /// <summary>Promove a chave pendente e grava o certificado emitido e a CA (pinning do servidor).</summary>
    public void CompletePending(string certificatePem, string caCertificatePem)
    {
        if (!File.Exists(PendingKey)) throw new InvalidOperationException("Não há chave pendente para este certificado.");
        using (X509Certificate2.CreateFromPem(certificatePem, File.ReadAllText(PendingKey))) { } // confere par chave/certificado
        File.WriteAllText(CertPath, certificatePem);
        File.WriteAllText(CaPath, caCertificatePem);
        File.Move(PendingKey, KeyPath, overwrite: true);
        Restrict(KeyPath);
    }

    public X509Certificate2 LoadClientCertificate()
    {
        using var pem = X509Certificate2.CreateFromPem(File.ReadAllText(CertPath), File.ReadAllText(KeyPath));
        // Reimporta via PKCS#12: o SslStream do Windows não aceita chaves efêmeras.
        return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>Quando o certificado foi gravado pela última vez (o receptor relê depois de uma renovação).</summary>
    public DateTime CertificateWrittenAt => File.GetLastWriteTimeUtc(CertPath);

    public X509Certificate2 LoadCaCertificate() => X509Certificate2.CreateFromPem(File.ReadAllText(CaPath));

    public bool NeedsRenewal(DateTimeOffset now)
    {
        using var cert = X509Certificate2.CreateFromPem(File.ReadAllText(CertPath));
        return new DateTimeOffset(cert.NotAfter.ToUniversalTime()) - now < RenewalWindow || !AllowsServerAuth(cert);
    }

    public const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    /// <summary>Sem EKU vale para tudo; com EKU, precisa de serverAuth para o receptor do envio direto (SDD §23, D18).</summary>
    public static bool AllowsServerAuth(X509Certificate2 cert)
        => cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault() is not { } eku
           || eku.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(o => o.Value == ServerAuthOid);

    /// <summary>O servidor só é aceito se o certificado dele foi emitido pela CA recebida no registro.</summary>
    public static bool IsIssuedBy(X509Certificate2 certificate, X509Certificate2 ca)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(certificate) && chain.ChainElements[^1].Certificate.Thumbprint == ca.Thumbprint;
    }

    private static void WriteSecret(string path, string content)
    {
        File.WriteAllText(path, content);
        Restrict(path);
    }

    private static void Restrict(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
