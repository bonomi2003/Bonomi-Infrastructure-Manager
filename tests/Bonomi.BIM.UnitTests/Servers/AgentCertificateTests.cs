using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.UnitTests.Servers;

[Trait("Req", "RF025")]
public class AgentCertificateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static Server Enrolled()
    {
        var (server, token) = Server.Register(new ServerRegistration("SQL-01", "sql-01", "10.8.0.21", null, Guid.NewGuid(), null, null, null), Now);
        server.EnrollAgent(token, "1.0.0", Now);
        return server;
    }

    [Fact]
    public void Bound_certificate_is_accepted_until_expiration()
    {
        var s = Enrolled();
        s.BindAgentCertificate("AAA", Now.AddDays(30), Now);

        Assert.True(s.Agent!.AcceptsCertificate("AAA", Now.AddDays(1)));
        Assert.False(s.Agent.AcceptsCertificate("AAA", Now.AddDays(31)));
        Assert.False(s.Agent.AcceptsCertificate("BBB", Now));
    }

    [Fact, Trait("Req", "CT022")]
    public void Revoked_agent_certificate_is_rejected()
    {
        var s = Enrolled();
        s.BindAgentCertificate("AAA", Now.AddDays(30), Now);
        s.RevokeAgent("comprometido", Now);
        Assert.False(s.Agent!.AcceptsCertificate("AAA", Now));
    }

    [Fact]
    public void Rotation_replaces_previous_certificate()
    {
        var s = Enrolled();
        s.BindAgentCertificate("OLD", Now.AddDays(30), Now);
        s.BindAgentCertificate("NEW", Now.AddDays(60), Now.AddDays(25));

        Assert.False(s.Agent!.AcceptsCertificate("OLD", Now.AddDays(26)));
        Assert.True(s.Agent.AcceptsCertificate("NEW", Now.AddDays(26)));
    }

    [Fact]
    public void Thumbprint_comparison_is_case_insensitive()
    {
        var s = Enrolled();
        s.BindAgentCertificate("abcdef", Now.AddDays(30), Now);
        Assert.True(s.Agent!.AcceptsCertificate("ABCDEF", Now));
    }

    [Fact]
    public void Cannot_bind_certificate_to_revoked_or_missing_agent()
    {
        var s = Enrolled();
        s.RevokeAgent("x", Now);
        Assert.Throws<DomainException>(() => s.BindAgentCertificate("A", Now.AddDays(1), Now));

        var (pending, _) = Server.Register(new ServerRegistration("X", "x", "10.0.0.1", null, Guid.NewGuid(), null, null, null), Now);
        Assert.Throws<DomainException>(() => pending.BindAgentCertificate("A", Now.AddDays(1), Now));
    }

    [Fact]
    public void Needs_renewal_when_less_than_seven_days_left()
    {
        var s = Enrolled();
        s.BindAgentCertificate("A", Now.AddDays(30), Now);
        Assert.False(s.Agent!.CertificateNeedsRenewal(Now.AddDays(22)));
        Assert.True(s.Agent.CertificateNeedsRenewal(Now.AddDays(24)));
    }
}
