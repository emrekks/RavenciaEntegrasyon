using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Ends a person's other sessions, in every workspace, and removes the phones they registered: "Diğer Tüm Oturumları Kapat" and a
// confirmed, replaced or turned-off authenticator (AuthEndpoints). The caller owns the transaction. A caller that also changes the user
// or this session saves that first: a sign-in or a phone registration under way then waits for it, and neither runs into the other's locks.
public static class UserSessionStore
{
    public static async Task<SessionEnd> EndOthersAsync(AppDbContext db, Guid userId, Guid currentSessionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The ids name the phones that go: a session opened meanwhile keeps its own, one already closed otherwise is not ended here.
        var others = await db.UserSessions.AcrossTenants("UserSession@UserSessionStore.EndOthersAsync")
            .Where(x => x.UserId == userId && x.Id != currentSessionId && x.State != SessionState.Revoked).Select(x => x.Id).ToListAsync(cancellationToken);
        var ended = await db.UserSessions.AcrossTenants("UserSession@UserSessionStore.EndOthersAsync").Where(x => others.Contains(x.Id) && x.State != SessionState.Revoked)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.State, SessionState.Revoked).SetProperty(s => s.RevokedAt, now), cancellationToken);
        return await SessionEnd.WithPhonesAsync(db, userId, others, ended, cancellationToken);
    }
}
