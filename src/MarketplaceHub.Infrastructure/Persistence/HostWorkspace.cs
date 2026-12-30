using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The workspace the installation was bootstrapped with (iam.bootstrap_state), the shop of the one who runs it. What costs or belongs
// to the installation itself is only its own: the server's backup, the size chart's design, the trials and how often the
// marketplaces are read (plan 4.1 and 5.4). Without the marker no workspace is it, the rule the server's backup already keeps
// (OffsiteBackupSettingsService.HostTenantAsync).
public sealed class HostWorkspace(AppDbContext db)
{
    public const string RefusedCode = "HOST_WORKSPACE_ONLY";
    public const string RefusedMessage = "Bu bölüm yalnız yazılımın yöneticisine açık.";
    internal const string BootstrapKey = "initial-owner";

    public Task<bool> IsHostAsync(Guid tenantId, CancellationToken cancellationToken) => IsHostAsync(db, tenantId, cancellationToken);

    internal static Task<bool> IsHostAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.BootstrapStates.AsNoTracking().AnyAsync(marker => marker.TenantId == tenantId && marker.Key == BootstrapKey, cancellationToken);

    // Whether it is known to be another firm's workspace; without the marker nobody's is.
    internal static async Task<bool> IsAnotherAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        await FindAsync(db, cancellationToken) is { } host && host != tenantId;

    // Which workspace it is, for the platform's own lists, whichever workspace asks; null without the marker.
    internal static Task<Guid?> FindAsync(AppDbContext db, CancellationToken cancellationToken) =>
        db.BootstrapStates.AcrossTenants("BootstrapState@HostWorkspace.FindAsync").AsNoTracking().Where(marker => marker.Key == BootstrapKey).Select(marker => (Guid?)marker.TenantId).SingleOrDefaultAsync(cancellationToken);

    // Whether the account works in the installation's own workspace, whichever workspace asks.
    internal static async Task<bool> HasMemberAsync(AppDbContext db, Guid userId, CancellationToken cancellationToken) =>
        await FindAsync(db, cancellationToken) is { } host && await db.TenantMemberships.AcrossTenants("TenantMembership@HostWorkspace.HasMemberAsync").AsNoTracking()
            .AnyAsync(member => member.TenantId == host && member.UserId == userId && member.Status == RecordStatus.Active, cancellationToken);
}
