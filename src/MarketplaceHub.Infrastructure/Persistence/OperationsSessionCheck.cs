using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The sessions behind the open realtime connections, judged the way every HTTP request judges them (ARC-004): the watcher
// closes the connections whose session is not in this list. Asked about the given session ids only; the tenant of each
// valid session comes with it so a session that moved to another tenant is not valid for the tenant it opened with.
public sealed class OperationsSessionCheck(AppDbContext db)
{
    public sealed record ValidSession(Guid SessionId, Guid TenantId);

    public Task<List<ValidSession>> ValidAsync(Guid[] sessionIds, DateTimeOffset now, CancellationToken cancellationToken) =>
        ValidSessions(db, sessionIds, now).ToListAsync(cancellationToken);

    // The same conditions SessionAuthMiddleware applies to a request that carries a tenant.
    public static IQueryable<ValidSession> ValidSessions(AppDbContext db, Guid[] sessionIds, DateTimeOffset now) =>
        from session in db.UserSessions.AcrossTenants("UserSession@OperationsSessionCheck.ValidSessions").AsNoTracking()
        join user in db.Users.AsNoTracking() on session.UserId equals user.Id
        where sessionIds.Contains(session.Id)
            && session.State == SessionState.Active
            && session.TenantId != null
            && session.ExpiresAt > now
            && session.AbsoluteExpiresAt > now
            && user.SessionVersion == session.SessionVersion
            && user.Status == "ACTIVE"
            && db.TenantMemberships.Any(membership => membership.TenantId == session.TenantId && membership.UserId == session.UserId && membership.Status == RecordStatus.Active
                && db.Tenants.Any(tenant => tenant.Id == membership.TenantId && tenant.Status == RecordStatus.Active))
        select new ValidSession(session.Id, session.TenantId!.Value);
}
