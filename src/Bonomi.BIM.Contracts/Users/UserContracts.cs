namespace Bonomi.BIM.Contracts.Users;

public sealed record CreateUserRequest(string Email, string Password, IReadOnlyList<string> Roles);

public sealed record UserDto(Guid Id, string Email, IReadOnlyList<string> Roles, bool TwoFactorEnabled);

public sealed record CurrentUserDto(
    Guid Id, string Email, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions,
    bool TwoFactorEnabled, bool MfaRequired, bool MfaSatisfied);

public sealed record AuditEntryDto(long Sequence, DateTimeOffset At, string Actor, string Origin, string Action, string Target, string Result, string? Details);

public sealed record AuditPage(IReadOnlyList<AuditEntryDto> Items, bool ChainValid, long? NextBefore = null);
