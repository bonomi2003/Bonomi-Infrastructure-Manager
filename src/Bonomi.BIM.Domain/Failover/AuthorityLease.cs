namespace Bonomi.BIM.Domain.Failover;

/// <summary>Autorização de escrita de um membro para uma geração, com expiração (seção 8.4).</summary>
public sealed record AuthorityLease(Guid MemberId, long Generation, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);
