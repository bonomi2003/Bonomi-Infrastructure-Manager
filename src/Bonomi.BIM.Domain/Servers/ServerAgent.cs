namespace Bonomi.BIM.Domain.Servers;

/// <summary>Identidade do Bonomi Infrastructure Agent instalado em um servidor (RF024).</summary>
public sealed class ServerAgent
{
    private ServerAgent() { }

    public Guid Id { get; private set; }
    public string CredentialHash { get; private set; } = "";
    public string Version { get; private set; } = "";
    public DateTimeOffset EnrolledAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public string? RevocationReason { get; private set; }
    public bool IsRevoked => RevokedAt is not null;

    internal static (ServerAgent Agent, string Credential) Create(string version, DateTimeOffset now)
    {
        var credential = Hashing.NewSecret(48);
        return (new ServerAgent
        {
            Id = Guid.CreateVersion7(now),
            CredentialHash = Hashing.Sha256Hex(credential),
            Version = version,
            EnrolledAt = now
        }, credential);
    }

    public bool VerifyCredential(string credential)
        => !IsRevoked && !string.IsNullOrEmpty(credential)
           && Hashing.FixedTimeEquals(CredentialHash, Hashing.Sha256Hex(credential));

    public bool IsOutdated(Version latest)
        => System.Version.TryParse(Version, out var current) && current < latest;

    internal void UpdateVersion(string version) => Version = version;

    internal void Revoke(string reason, DateTimeOffset now)
    {
        RevokedAt ??= now;
        RevocationReason = reason;
    }
}
