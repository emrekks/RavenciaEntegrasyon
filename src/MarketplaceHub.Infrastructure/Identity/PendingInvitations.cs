using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Identity;

public static class PendingInvitations
{
    // Whether an account that has no open workspace may still sign in: an open workspace waits for its answer. Such a session reaches its
    // invitations and nothing else (SessionStateBoundaryMiddleware).
    public static Task<bool> AnyAsync(AppDbContext db, Guid userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.TenantInvitations.AcrossTenants("TenantInvitation@PendingInvitations.AnyAsync").AnyAsync(invitation => invitation.UserId == userId && invitation.DeclinedAt == null && invitation.ExpiresAt > now
            && db.Tenants.Any(tenant => tenant.Id == invitation.TenantId && tenant.Status == RecordStatus.Active), cancellationToken);
}
