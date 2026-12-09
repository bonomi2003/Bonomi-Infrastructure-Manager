using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Application.Agents;
using Bonomi.BIM.Application.Servers;
using Bonomi.BIM.Contracts.Agents;
using Bonomi.BIM.Contracts.Servers;
using Bonomi.BIM.Domain;

namespace Bonomi.BIM.UnitTests.Application;

internal sealed class FakeCertificateAuthority : IAgentCertificateAuthority
{
    private int _n;
    public string CaCertificatePem => "CA-PEM";
    public IssuedCertificate IssueAgentCertificate(string csrPem, Guid agentId, DateTimeOffset now)
    {
        if (csrPem == "invalid") throw new DomainException("CSR inválido.");
        return new IssuedCertificate($"CERT-{++_n}", $"THUMB{_n}", now.AddDays(30));
    }
}

[Trait("Req", "RF025")]
public class AgentCertificateServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private readonly FakeClock _clock = new(Now);
    private readonly InMemoryServerRepository _repo = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly ServerService _sut;

    public AgentCertificateServiceTests() => _sut = new ServerService(_repo, _audit, _clock, new FakeCertificateAuthority());

    private async Task<EnrollAgentResponse> EnrollWithCsr()
    {
        var reg = await _sut.RegisterAsync(new CreateServerRequest("SQL-01", null, "10.8.0.21", null, Guid.NewGuid(), null, null, null), new Actor("a", "o"), default);
        return await _sut.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.0.0", "CSR"), "o", default);
    }

    [Fact]
    public async Task Enroll_with_csr_returns_certificate_and_ca()
    {
        var r = await EnrollWithCsr();
        Assert.Equal("CERT-1", r.CertificatePem);
        Assert.Equal("CA-PEM", r.CaCertificatePem);
        Assert.Equal(Now.AddDays(30), r.CertificateExpiresAt);
        Assert.Equal("THUMB1", _repo.Servers.Single().Agent!.CertificateThumbprint);
    }

    [Fact]
    public async Task Enroll_with_invalid_csr_fails_without_consuming_token()
    {
        var reg = await _sut.RegisterAsync(new CreateServerRequest("SQL-02", null, "10.8.0.22", null, Guid.NewGuid(), null, null, null), new Actor("a", "o"), default);
        await Assert.ThrowsAsync<DomainException>(() =>
            _sut.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.0.0", "invalid"), "o", default));

        var ok = await _sut.EnrollAgentAsync(new EnrollAgentRequest(reg.Server.Id, reg.EnrollmentToken, "1.0.0", "CSR"), "o", default);
        Assert.NotNull(ok.CertificatePem);
    }

    [Fact]
    public async Task Heartbeat_by_certificate_requires_current_thumbprint()
    {
        var r = await EnrollWithCsr();
        await _sut.RecordHeartbeatByCertificateAsync(r.AgentId, "thumb1", HeartbeatRequest.Empty, default);
        Assert.NotNull(_repo.Servers.Single().LastHeartbeatAt);

        await Assert.ThrowsAsync<UnauthorizedAgentException>(() =>
            _sut.RecordHeartbeatByCertificateAsync(r.AgentId, "OUTRO", HeartbeatRequest.Empty, default));
        await Assert.ThrowsAsync<UnauthorizedAgentException>(() =>
            _sut.RecordHeartbeatByCertificateAsync(Guid.NewGuid(), "THUMB1", HeartbeatRequest.Empty, default));
    }

    [Fact, Trait("Req", "CT022")]
    public async Task Revoked_agent_certificate_is_rejected()
    {
        var r = await EnrollWithCsr();
        await _sut.RevokeAgentAsync(r.AgentId, "comprometido", new Actor("admin", "o"), default);
        await Assert.ThrowsAsync<UnauthorizedAgentException>(() =>
            _sut.RecordHeartbeatByCertificateAsync(r.AgentId, "THUMB1", HeartbeatRequest.Empty, default));
    }

    [Fact]
    public async Task Renewal_rotates_certificate_and_is_audited()
    {
        var r = await EnrollWithCsr();

        var renewed = await _sut.RenewCertificateAsync(r.AgentId, "THUMB1", "CSR2", default);

        Assert.Equal("CERT-2", renewed.CertificatePem);
        await Assert.ThrowsAsync<UnauthorizedAgentException>(() =>
            _sut.RecordHeartbeatByCertificateAsync(r.AgentId, "THUMB1", HeartbeatRequest.Empty, default));
        await _sut.RecordHeartbeatByCertificateAsync(r.AgentId, "THUMB2", HeartbeatRequest.Empty, default);
        Assert.Contains(_audit.Entries, e => e.Action == "agent.certificate.renew");
    }

    [Fact]
    public async Task Renewal_requires_current_certificate()
    {
        var r = await EnrollWithCsr();
        await Assert.ThrowsAsync<UnauthorizedAgentException>(() => _sut.RenewCertificateAsync(r.AgentId, "X", "CSR2", default));
    }
}
