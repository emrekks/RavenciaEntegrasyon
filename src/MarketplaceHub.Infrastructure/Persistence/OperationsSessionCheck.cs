using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The sessions behind the open realtime connections, judged the way every HTTP request judges them (ARC-004): the watcher
// closes the connections whose session is not in this list. Asked about the given session ids only; the tenant of each
// valid session comes with it so a session that moved to another tenant is not valid for the tenant it opened with.
public sealed class OperationsSessionCheck(AppDbContext db)
{
    public sealed record ValidSession(Guid SessionId, Guid TenantId);

    // async, so that it stays a frame of its own in a release build: the tenant shadow knows this read by the method's name.
    public async Task<List<ValidSession>> ValidAsync(Guid[] sessionIds, DateTimeOffset now, CancellationToken cancellationToken) =>
        await ValidSessions(db, sessionIds, now).ToListAsync(cancellationToken);

    // The same conditions SessionAuthMiddleware applies to a request that carries a tenant; a support session (SupportSessionService) has no membership.
    public static IQueryable<ValidSession> ValidSessions(AppDbContext db, Guid[] sessionIds, DateTimeOffset now)
    {
        var sessions = db.UserSessions.AcrossTenants("UserSession@OperationsSessionCheck.ValidSessions").AsNoTracking();
        // The administrator's own session is in his own workspace, the support session in the firm's: found by its id, whatever its tenant.
        var ownSessions = db.UserSessions.AcrossTenants("UserSession@OperationsSessionCheck.ValidAsync").AsNoTracking();
        return from session in sessions
               join user in db.Users.AsNoTracking() on session.UserId equals user.Id
               where sessionIds.Contains(session.Id)
                   && session.State == SessionState.Active
                   && session.TenantId != null
                   && session.ExpiresAt > now
                   && session.AbsoluteExpiresAt > now
                   && user.SessionVersion == session.SessionVersion
                   && user.Status == "ACTIVE"
                   && (session.SupportOfSessionId != null ? db.PlatformAdministrators.Any(administrator => administrator.UserId == session.UserId && administrator.RevokedAt == null)
                       && db.Tenants.Any(tenant => tenant.Id == session.TenantId && tenant.Status == RecordStatus.Active)
                       && ownSessions.Any(own => own.Id == session.SupportOfSessionId && own.UserId == session.UserId && own.State == SessionState.Active && own.ExpiresAt > now && own.AbsoluteExpiresAt > now)
                   : db.TenantMemberships.Any(membership => membership.TenantId == session.TenantId && membership.UserId == session.UserId && membership.Status == RecordStatus.Active
                       && db.Tenants.Any(tenant => tenant.Id == membership.TenantId && tenant.Status == RecordStatus.Active)))
               select new ValidSession(session.Id, session.TenantId!.Value);
    }
}
