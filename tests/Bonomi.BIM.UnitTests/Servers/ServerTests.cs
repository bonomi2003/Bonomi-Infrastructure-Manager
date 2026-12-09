using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.UnitTests.Servers;

public class ServerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly CommunicationThresholds Thresholds = CommunicationThresholds.Default; // 30s / 60s

    private static (Server server, string token) NewServer()
        => Server.Register(new ServerRegistration(
            Name: "APP-01", Hostname: "app-01", PrivateIp: "10.8.0.11", PublicIp: null,
            EnvironmentId: Guid.NewGuid(), Provider: "Hetzner", Datacenter: "FSN1", Purpose: "Aplicação"), Now);

    [Fact, Trait("Req", "US001")]
    public void New_server_is_pending_with_enrollment_token()
    {
        var (server, token) = NewServer();

        Assert.NotEqual(Guid.Empty, server.Id);
        Assert.Equal(ServerStatus.Pending, server.GetStatus(Now, Thresholds));
        Assert.NotNull(server.EnrollmentToken);
        Assert.True(server.EnrollmentToken!.IsValid(token, Now));
    }

    [Theory]
    [InlineData("", "10.0.0.1")]
    [InlineData("APP-01", "")]
    public void Name_and_ip_are_required(string name, string ip)
    {
        Assert.Throws<DomainException>(() => Server.Register(new ServerRegistration(
            name, "h", ip, null, Guid.NewGuid(), null, null, null), Now));
    }

    [Fact, Trait("Req", "RF024")]
    public void Enroll_with_valid_token_creates_unique_agent_identity()
    {
        var (server, token) = NewServer();

        var credential = server.EnrollAgent(token, "1.0.0", Now);

        Assert.NotNull(server.Agent);
        Assert.NotEqual(Guid.Empty, server.Agent!.Id);
        Assert.False(string.IsNullOrWhiteSpace(credential));
        Assert.True(server.Agent.VerifyCredential(credential));
        Assert.False(server.Agent.VerifyCredential("other"));
    }

    [Fact, Trait("Req", "RF023")]
    public void Enroll_with_invalid_token_fails()
    {
        var (server, _) = NewServer();
        Assert.Throws<DomainException>(() => server.EnrollAgent("bad", "1.0.0", Now));
    }

    [Fact, Trait("Req", "RF023")]
    public void Enrollment_token_cannot_be_reused()
    {
        var (server, token) = NewServer();
        server.EnrollAgent(token, "1.0.0", Now);
        Assert.Throws<DomainException>(() => server.EnrollAgent(token, "1.0.0", Now));
    }

    [Fact, Trait("Req", "RF017")]
    public void Heartbeat_moves_server_online_and_updates_inventory()
    {
        var (server, token) = NewServer();
        server.EnrollAgent(token, "1.0.0", Now);

        server.RecordHeartbeat(new Heartbeat("Ubuntu 24.04", 2, 8L * 1024 * 1024 * 1024, 80L * 1024 * 1024 * 1024, "1.0.0"), Now);

        Assert.Equal(ServerStatus.Online, server.GetStatus(Now.AddSeconds(5), Thresholds));
        Assert.Equal("Ubuntu 24.04", server.OperatingSystem);
        Assert.Equal(2, server.CpuCount);
    }

    [Theory, Trait("Req", "RF017")]
    [InlineData(29, ServerStatus.Online)]
    [InlineData(31, ServerStatus.Unreachable)]
    [InlineData(61, ServerStatus.Offline)]
    public void Status_derives_from_last_heartbeat(int secondsSince, ServerStatus expected)
    {
        var (server, token) = NewServer();
        server.EnrollAgent(token, "1.0.0", Now);
        server.RecordHeartbeat(Heartbeat.Empty, Now);

        Assert.Equal(expected, server.GetStatus(Now.AddSeconds(secondsSince), Thresholds));
    }

    [Fact, Trait("Req", "RF020")]
    public void Server_in_maintenance_reports_maintenance_regardless_of_heartbeat()
    {
        var (server, token) = NewServer();
        server.EnrollAgent(token, "1.0.0", Now);
        server.RecordHeartbeat(Heartbeat.Empty, Now);

        server.SetMaintenance(true, Now);

        Assert.Equal(ServerStatus.Maintenance, server.GetStatus(Now.AddMinutes(10), Thresholds));
        server.SetMaintenance(false, Now);
        Assert.Equal(ServerStatus.Offline, server.GetStatus(Now.AddMinutes(10), Thresholds));
    }

    [Fact, Trait("Req", "CT022")]
    public void Revoked_agent_cannot_send_heartbeat()
    {
        var (server, token) = NewServer();
        var credential = server.EnrollAgent(token, "1.0.0", Now);

        server.RevokeAgent("comprometido", Now);

        Assert.False(server.Agent!.VerifyCredential(credential));
        Assert.Throws<DomainException>(() => server.RecordHeartbeat(Heartbeat.Empty, Now));
    }

    [Fact]
    public void Heartbeat_without_agent_fails()
    {
        var (server, _) = NewServer();
        Assert.Throws<DomainException>(() => server.RecordHeartbeat(Heartbeat.Empty, Now));
    }

    [Fact, Trait("Req", "RF032")]
    public void Detects_outdated_agent()
    {
        var (server, token) = NewServer();
        server.EnrollAgent(token, "1.2.0", Now);

        Assert.True(server.Agent!.IsOutdated(new Version(1, 3, 0)));
        Assert.False(server.Agent!.IsOutdated(new Version(1, 2, 0)));
    }
}
