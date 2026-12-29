namespace Bonomi.BIM.Contracts.Users;

public sealed record CreateUserRequest(string Email, string Password, IReadOnlyList<string> Roles, string? DisplayName = null);

public sealed record UserDto(Guid Id, string Email, IReadOnlyList<string> Roles, bool TwoFactorEnabled, string? DisplayName = null, bool Disabled = false);

// ---- Usuários e "Meus dados" (SDD §40) ----
public sealed record UpdateUserRequest(string? DisplayName, IReadOnlyList<string> Roles);

public sealed record SetPasswordRequest(string NewPassword);

public sealed record UpdateMeRequest(string? DisplayName);

public sealed record ChangeEmailRequest(string NewEmail, string CurrentPassword);

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

/// <summary>Code: do aplicativo autenticador ou de recuperação.</summary>
public sealed record ResetMyMfaRequest(string CurrentPassword, string Code);

public sealed record CurrentUserDto(
    Guid Id, string Email, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions,
    bool TwoFactorEnabled, bool MfaRequired, bool MfaSatisfied, string? DisplayName = null);

public sealed record AuditEntryDto(long Sequence, DateTimeOffset At, string Actor, string Origin, string Action, string Target, string Result, string? Details);

public sealed record AuditPage(IReadOnlyList<AuditEntryDto> Items, bool ChainValid, long? NextBefore = null);
