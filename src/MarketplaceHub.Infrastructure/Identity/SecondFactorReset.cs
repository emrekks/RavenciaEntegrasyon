using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Identity;

// Takes the second factor off an account whose authenticator is lost, for whoever may do it: Ayarlar › Kullanıcılar, the platform
// administrator, the host's command. The one place it is done; each of them checks its own right to it and records it.
public static class SecondFactorReset
{
    // In the caller's transaction and before its save: the authenticator, an unfinished new one and every recovery code are gone, every
    // session of the person ends and its phones stop, in every workspace. The password stays as it is.
    public static async Task<SessionEnd> ClearAsync(AppDbContext db, ApplicationUser user, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("A second factor is cleared inside the caller's transaction.");
        var security = await db.UserSecurities.SingleOrDefaultAsync(row => row.UserId == user.Id, cancellationToken);
        if (security is null) db.UserSecurities.Add(new UserSecurity { UserId = user.Id, TotpState = TotpState.Disabled });
        else
        {
            security.TotpState = TotpState.Disabled; security.ProtectedTotpSecret = null; security.EnrollmentExpiresAt = null; security.PendingProtectedTotpSecret = null;
            security.PendingEnrollmentExpiresAt = null; security.LastAcceptedTimeStep = null; security.RecoveryBatchId = null; security.BumpVersion();
        }
        await db.RecoveryCodes.Where(code => code.UserId == user.Id && code.InvalidatedAt == null).ExecuteUpdateAsync(set => set.SetProperty(code => code.InvalidatedAt, now), cancellationToken);
        user.BumpSessionVersion(); user.UpdatedAt = now;
        var open = db.UserSessions.AcrossTenants("UserSession@SecondFactorReset.ClearAsync").Where(session => session.UserId == user.Id && session.State != SessionState.Revoked);
        var ids = await open.Select(session => session.Id).ToListAsync(cancellationToken);
        var ended = await open.Where(session => ids.Contains(session.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.State, SessionState.Revoked).SetProperty(session => session.RevokedAt, now), cancellationToken);
        return await SessionEnd.WithPhonesAsync(db, user.Id, ids, ended, cancellationToken);
    }
}
