namespace MarketplaceHub.Domain;

public enum RecordStatus { Active, Disabled }
public enum MembershipRole { Owner, Administrator, Operations, Accounting, ReadOnly }
public enum SessionState { PasswordChangeRequired, MfaChallenge, Active, Revoked }
public enum TotpState { Disabled, Pending, Enabled }

public sealed class Tenant : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public required string Code { get; set; }
    public required string DisplayName { get; set; }
    public RecordStatus Status { get; set; } = RecordStatus.Active;
    public string Timezone { get; set; } = "Europe/Istanbul";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    // When the tenant was last closed (TenantLifecycleService).
    public DateTimeOffset? ClosedAt { get; set; }
    // Since when the reopened tenant sends no stock, price or product because its stores' orders are not read yet (TenantReopeningService);
    // null: nothing is held. SendReleasedAt: when the last such hold ended.
    public DateTimeOffset? SendHeldSince { get; set; }
    public DateTimeOffset? SendReleasedAt { get; set; }
    // Kalıcı Olarak Sil (TenantDeletionService): asked for, begun (from here on nothing takes it back) and done. The row itself stays, for its name.
    public DateTimeOffset? DeletionRequestedAt { get; set; }
    public DateTimeOffset? DeletionStartedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    // The package whose limits it runs with (WorkspacePackage); null: the first one, and for the installation's own workspace none at all.
    public Guid? PackageId { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class TenantSetting : IConcurrencyVersioned
{
    public Guid TenantId { get; set; }
    public required string Key { get; set; }
    public required string ValueJson { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; }
}

public sealed class TenantMembership : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public MembershipRole Role { get; set; }
    public RecordStatus Status { get; set; } = RecordStatus.Active;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; }
}

/// <summary>
/// API-GUVENLIK-6: an existing account asked to join a workspace, not yet answered. It grants nothing: it is not a
/// membership, so every membership check (sign-in, the session's role, the realtime hub, the user guards) ignores it.
/// Accepting it adds the membership and removes the row; declining or withdrawing removes the row. The e-mail and name
/// are the ones the inviter typed, never read back from the account.
/// </summary>
public sealed class TenantInvitation
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(14);

    /// <summary>How long a declined invitation stops the same workspace from inviting the same account again.</summary>
    public static readonly TimeSpan DeclineQuiet = TimeSpan.FromDays(7);

    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public MembershipRole Role { get; set; }
    public required string Email { get; set; }
    public required string DisplayName { get; set; }
    public Guid InvitedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>When the invited account declined it; a declined invitation is never listed to it or accepted.</summary>
    public DateTimeOffset? DeclinedAt { get; set; }
}

public sealed class UserSecurity : IConcurrencyVersioned
{
    public Guid UserId { get; set; }
    public TotpState TotpState { get; set; }
    public string? ProtectedTotpSecret { get; set; }
    public DateTimeOffset? EnrollmentExpiresAt { get; set; }
    // A replacement enrollment must not overwrite an already enabled factor
    // until the new code is confirmed. These fields hold only the candidate.
    public string? PendingProtectedTotpSecret { get; set; }
    public DateTimeOffset? PendingEnrollmentExpiresAt { get; set; }
    public long? LastAcceptedTimeStep { get; set; }
    public Guid? RecoveryBatchId { get; set; }
    public long Version { get; set; }
}

/// <summary>
/// An account that manages the installation itself (Admin Paneli: the workspaces, their opening and closing). It belongs to the
/// account, not to a role in a workspace: owning a workspace does not give it. The first row is the installation's first owner.
/// </summary>
public sealed class PlatformAdministrator
{
    public Guid UserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class RecoveryCode
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid BatchId { get; set; }
    public required string CodeDigest { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public DateTimeOffset? InvalidatedAt { get; set; }
}

public sealed class UserSession
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid? TenantId { get; set; }
    public SessionState State { get; set; }
    public required string TokenHash { get; set; }
    public long SessionVersion { get; set; }
    public DateTimeOffset IssuedAt { get; set; }
    // Unused since the step-up re-authentication was removed (21 Oct 2026); the column stays, nothing reads or writes it.
    public DateTimeOffset? ReauthenticatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset AbsoluteExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    // Wrong second-factor codes (TOTP or recovery) entered in this session; the session is revoked at five.
    public int MfaFailedAttempts { get; set; }
    // The platform administrator looking at a firm's panel (SupportSessionService): his own session this one was opened from, which waits meanwhile.
    // UserId is his, TenantId the firm's, and he is no member of it. Null for every other session.
    public Guid? SupportOfSessionId { get; set; }
}

public sealed class BootstrapState : IConcurrencyVersioned
{
    public required string Key { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
    public Guid TenantId { get; set; }
    public Guid OwnerUserId { get; set; }
    public required string ConfigurationFingerprint { get; set; }
    public long Version { get; set; }
}
