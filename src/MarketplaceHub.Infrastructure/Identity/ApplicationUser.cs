using Microsoft.AspNetCore.Identity;

namespace MarketplaceHub.Infrastructure.Identity;

public sealed class ApplicationUser : IdentityUser<Guid>
{
    private long sessionVersion;

    public required string DisplayName { get; set; }
    public string Status { get; set; } = "ACTIVE";
    public bool ForcePasswordChange { get; set; } = true;
    public long SessionVersion { get => sessionVersion; init => sessionVersion = value; }
    public DateTimeOffset? LastLoginAt { get; set; }
    /// <summary>When the password was last set, by the person or as a one-time password; null: not since this is recorded.</summary>
    public DateTimeOffset? PasswordChangedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// Every session opened until now stops counting. The stamp moves with the version: Identity writes the whole user row, and a request that
    /// read it before (a wrong password being counted) is refused instead of writing the earlier version back.
    /// </summary>
    public void BumpSessionVersion()
    {
        sessionVersion++;
        ConcurrencyStamp = Guid.NewGuid().ToString();
    }
}
