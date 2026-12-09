namespace Bonomi.BIM.Domain.Servers;

/// <summary>Token temporário de instalação do agente (RF023). Somente o hash é persistido.</summary>
public sealed record EnrollmentToken(string Hash, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, DateTimeOffset? UsedAt)
{
    public static (EnrollmentToken Token, string PlainText) Issue(DateTimeOffset now, TimeSpan validity)
    {
        var plain = Hashing.NewSecret();
        return (new EnrollmentToken(Hashing.Sha256Hex(plain), now, now.Add(validity), null), plain);
    }

    public bool IsValid(string plainText, DateTimeOffset now)
        => UsedAt is null
           && now <= ExpiresAt
           && !string.IsNullOrEmpty(plainText)
           && Hashing.FixedTimeEquals(Hash, Hashing.Sha256Hex(plainText));

    public EnrollmentToken MarkUsed(DateTimeOffset now) => this with { UsedAt = now };
}
