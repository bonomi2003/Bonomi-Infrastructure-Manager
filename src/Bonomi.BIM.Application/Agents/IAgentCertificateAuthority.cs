namespace Bonomi.BIM.Application.Agents;

public sealed record IssuedCertificate(string CertificatePem, string Thumbprint, DateTimeOffset NotAfter);

/// <summary>CA interna que emite os certificados mTLS dos agentes (SDD §12.5).</summary>
public interface IAgentCertificateAuthority
{
    string CaCertificatePem { get; }
    IssuedCertificate IssueAgentCertificate(string csrPem, Guid agentId, DateTimeOffset now);
}
